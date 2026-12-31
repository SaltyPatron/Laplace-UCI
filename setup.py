#!/usr/bin/env python3
"""Install and publish the configured Linux UCI service using host-local secret files."""
import argparse
import grp
import hashlib
import json
import os
from pathlib import Path
import pwd
import re
import shutil
import socket
import subprocess
import tempfile
import time
import urllib.request


def run(argv):
    subprocess.run(argv, check=True)


def write(path, value, mode=0o600, owner=None):
    path = Path(path)
    if path.is_symlink():
        raise ValueError('Refusing symlink: ' + str(path))
    fd, tmp = tempfile.mkstemp(dir=path.parent, prefix='.install-')
    try:
        with os.fdopen(fd, 'w') as stream:
            os.fchmod(stream.fileno(), mode)
            if owner:
                os.fchown(stream.fileno(), owner.pw_uid, owner.pw_gid)
            stream.write(value)
            stream.flush()
            os.fsync(stream.fileno())
        os.replace(tmp, path)
    finally:
        if os.path.exists(tmp):
            os.unlink(tmp)


def foreign_environment(path):
    """Another service's private file. The UCI account must not be told to read it."""
    text = str(path)
    return Path(text).name == 'laplace-api.env' or text == '/opt/laplace/app/laplace-api.env'


def scrub_connector(connector):
    changed = False
    profiles = connector.get('profiles') if isinstance(connector, dict) else None
    if not isinstance(profiles, dict):
        return False
    for profile in profiles.values():
        files = profile.get('environmentFiles') if isinstance(profile, dict) else None
        if not isinstance(files, list):
            continue
        kept = [item for item in files if not foreign_environment(item)]
        if kept != files:
            profile['environmentFiles'] = kept
            changed = True
    return changed


def point_current(install, release):
    candidate = install / '.current.new'
    if candidate.is_symlink() or candidate.exists():
        candidate.unlink()
    candidate.symlink_to(release.relative_to(install))
    os.replace(candidate, install / 'current')


def inventory(directory):
    if directory.is_symlink() or not directory.is_dir():
        raise ValueError('Invalid connector directory: ' + str(directory))
    files = {}
    for item in directory.rglob('*'):
        if item.is_symlink() or not (item.is_file() or item.is_dir()):
            raise ValueError('Unexpected entry in UCI release: ' + str(item))
        if item.is_file():
            files[item.relative_to(directory).as_posix()] = hashlib.sha256(item.read_bytes()).hexdigest()
    return files


def prepare_release(install, source, revision):
    """Keep different builds of the same source immutable and independently verifiable."""
    selected = inventory(source)
    if 'revision.txt' in selected and (source / 'revision.txt').read_text().strip() != revision:
        raise ValueError('UCI package revision differs from selected revision')
    digest = hashlib.sha256(json.dumps(selected, sort_keys=True, separators=(',', ':')).encode()).hexdigest()
    generation = install / ('sha256-' + digest)
    if generation.is_symlink():
        raise ValueError('Refusing linked UCI generation: ' + str(generation))
    if not generation.exists():
        generation.mkdir(mode=0o755)
        generation.chmod(0o755)
    if generation.stat().st_mode & 0o001 == 0:
        raise PermissionError('The connector service must be able to traverse ' + str(generation))
    release = generation / revision
    if release.is_symlink():
        raise ValueError('Refusing linked release directory: ' + str(release))
    if not release.exists():
        with tempfile.TemporaryDirectory(prefix='.release-', dir=generation) as work:
            candidate = Path(work) / revision
            shutil.copytree(source, candidate, symlinks=True)
            if inventory(candidate) != selected:
                raise RuntimeError('UCI package changed while preparing ' + revision)
            for item in candidate.rglob('*'):
                item.chmod(0o755 if item.is_dir() or item.name == 'laplace-uci-connect' else 0o644)
            candidate.chmod(0o755)
            candidate.rename(release)
    if inventory(release) != selected or not os.access(release / 'laplace-uci-connect', os.X_OK):
        raise RuntimeError('UCI release bytes or permissions differ from selected package: ' + revision)
    return release


def publish(installation, source, revision, prepare_only=False):
    c = json.loads(installation.read_text())
    if c['host'].lower() != socket.gethostname().lower().split('.')[0]:
        raise ValueError('Installation belongs to another host.')
    if not re.fullmatch(r'[a-f0-9]{7,64}', revision):
        raise ValueError('A source revision is required.')
    install, service = Path(c['install_directory']), c['service']
    if not (install / 'current').is_symlink() or not Path('/etc/systemd/system/' + service + '-restart.path').is_file():
        raise SystemExit('UCI connector is not installed for unprivileged publication on this host: run once '
                         'sudo python3 setup.py --installation ' + str(installation))
    if not (source / 'laplace-uci-connect').is_file():
        raise ValueError('Publish the Linux connector before publication.')
    def invocation():
        return subprocess.check_output(
            ['systemctl', 'show', '-p', 'InvocationID', '--value', service], text=True).strip()

    if not os.access(install, os.W_OK):
        raise PermissionError(f"{install} must be writable by the declared deployment group {c.get('deploy_group')}")
    run(['systemctl', 'is-active', '--quiet', service + '-restart.path'])
    previous = invocation()
    release = prepare_release(install, source, revision)
    if prepare_only:
        print(f'Prepared UCI connector {revision} in {release}')
        return
    point_current(install, release)
    (install / '.restart').write_text(revision + '\n')
    listen = c['connector']['listen'].rstrip('/') + '/health/live'
    time.sleep(2)
    for _ in range(60):
        try:
            with urllib.request.urlopen(listen, timeout=2) as response:
                current = invocation()
                if (response.status == 200 and current and current != previous
                        and (install / 'current').resolve() == release.resolve()
                        and subprocess.run(['systemctl', 'is-active', '--quiet', service]).returncode == 0):
                    print(f'Published UCI connector {revision} to {service} invocation {current}')
                    return
        except OSError:
            pass
        time.sleep(1)
    raise RuntimeError('UCI connector did not answer ' + listen + ' after publishing ' + revision)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--installation')
    parser.add_argument('--secrets', help='Optional local JSON file containing UCI secret fields to write into state/secrets')
    parser.add_argument('--refresh', help='Rewrite the installed connector and restart its service.')
    parser.add_argument('--publish', help='Publish a new revision into an installed connector (deploy group; no root).')
    parser.add_argument('--prepare-only', action='store_true', help='Verify and stage the package without switching or restarting.')
    parser.add_argument('--source', help='Published connector directory for --publish.')
    parser.add_argument('--revision', help='Source revision for --publish.')
    args = parser.parse_args()
    if args.prepare_only and not args.publish:
        parser.error('--prepare-only requires --publish')
    if args.publish:
        if not args.source:
            parser.error('--publish requires --source')
        publish(Path(args.publish), Path(args.source), args.revision or '', args.prepare_only)
        return
    if args.refresh:
        if os.geteuid() != 0:
            parser.error('Run this refresh with sudo.')
        installed = Path(args.refresh)
        c = json.loads(installed.read_text())
        delivered = Path('/opt/laplace/app/uci-connector/installations') / (c['host'] + '.json')
        if delivered.is_file():
            d = json.loads(delivered.read_text())
            if d.get('host', '').lower() == c['host'].lower() and isinstance(d.get('connector'), dict):
                scrub_connector(d['connector'])
                for field in ('listen', 'profiles', 'engines'):
                    if field in d['connector']:
                        c['connector'][field] = d['connector'][field]
        scrub_connector(c['connector'])
        configuration = Path(c['configuration_directory'])
        account = pwd.getpwnam(c['user'])
        config_path = configuration / 'connector.json'
        write(config_path, json.dumps(c['connector'], indent=2), 0o640)
        os.chown(config_path, 0, account.pw_gid)
        write(installed, json.dumps(c), 0o640)
        os.chown(installed, 0, account.pw_gid)
        run(['systemctl', 'restart', c['service'] + '.service'])
        write(configuration / 'refresh-receipt.json', json.dumps({'refreshed_at': time.time()}), 0o644)
        return
    if not args.installation:
        parser.error('--installation is required.')
    if os.geteuid() != 0:
        parser.error('Run this installation operation with sudo.')
    c = json.loads(Path(args.installation).read_text())
    if c['host'].lower() != socket.gethostname().lower().split('.')[0]:
        raise ValueError('Installation belongs to another host.')
    user, service = c['user'], c['service']
    if not re.fullmatch(r'[a-z][a-z0-9-]{0,30}', user) or not re.fullmatch(r'[a-z][a-z0-9-]+', service):
        raise ValueError('Invalid service identity.')
    for key in ['install_directory', 'state_directory', 'configuration_directory', 'publish_directory']:
        if not re.fullmatch(r'/[a-zA-Z0-9_./-]+', c[key]) or '..' in Path(c[key]).parts:
            raise ValueError('Invalid installation path: ' + key)
    source = Path(c['publish_directory']).resolve()
    if not (source / 'laplace-uci-connect').is_file():
        raise ValueError('Publish the Linux connector before installation.')
    try:
        account = pwd.getpwnam(user)
    except KeyError:
        run(['useradd', '--system', '--home-dir', c['state_directory'], '--shell', '/usr/sbin/nologin', user])
        account = pwd.getpwnam(user)
    install, state, configuration = (Path(c[k]) for k in ['install_directory', 'state_directory', 'configuration_directory'])
    for directory, private in [(install, False), (state, True), (configuration, True), (state / 'secrets', True), (state / 'logs', True)]:
        if directory.is_symlink():
            raise ValueError('Configured directory must not be a symlink: ' + str(directory))
        directory.mkdir(parents=True, exist_ok=True)
        directory.chmod(0o750 if private else 0o755)
        service_owned = directory == state or directory.parent == state
        os.chown(directory, account.pw_uid if service_owned else 0, account.pw_gid)
    deploy_group = c.get('deploy_group')
    if not deploy_group and c.get('host'):
        declared = Path(__file__).resolve().parent / 'installations' / f"{c['host']}.json"
        if declared.is_file():
            try:
                deploy_group = json.loads(declared.read_text()).get('deploy_group')
                if deploy_group:
                    c['deploy_group'] = deploy_group
            except Exception:
                pass
    if deploy_group:
        install.chmod(0o2775)
        os.chown(install, 0, grp.getgrnam(deploy_group).gr_gid)
    revision = c['revision']
    if not re.fullmatch(r'[a-f0-9]{7,64}', revision):
        raise ValueError('A source revision is required.')
    release = prepare_release(install, source, revision)
    point_current(install, release)
    connector = c['connector']
    scrub_connector(connector)
    config_path = configuration / 'connector.json'
    write(configuration / 'installation.json', json.dumps(c), 0o640)
    os.chown(configuration / 'installation.json', 0, account.pw_gid)
    write(configuration / 'setup.py', Path(__file__).read_text(), 0o644)
    write(config_path, json.dumps(connector, indent=2), 0o640)
    os.chown(config_path, 0, account.pw_gid)
    for filename, content in c.get('public_files', {}).items():
        if Path(filename).name != filename or not isinstance(content, str):
            raise ValueError('Public supporting files must be text inside the configuration directory.')
        write(configuration / filename, content, 0o640)
        os.chown(configuration / filename, 0, account.pw_gid)
    if args.secrets:
        record = json.loads(Path(args.secrets).read_text())
        for field, filename in c.get('secret_files', {}).items():
            if Path(filename).name != filename or not isinstance(record.get(field), str) or not record[field]:
                raise ValueError('Missing or invalid UCI credential field: ' + field)
            write(state / 'secrets' / filename, record[field], 0o600, owner=account)
        write(state / 'credential-receipt.json', json.dumps({'source': 'host-local', 'rendered_at': time.time()}), 0o640, owner=account)
    else:
        for field, filename in c.get('secret_files', {}).items():
            if not (state / 'secrets' / filename).is_file():
                raise ValueError('Missing host-local UCI credential file: ' + str(state / 'secrets' / filename))
    common = f'User={user}\nGroup={grp.getgrgid(account.pw_gid).gr_name}\nUMask=0077\nNoNewPrivileges=true\nProtectSystem=strict\nProtectHome=true\nReadWritePaths={state}\nRestart=on-failure\nRestartSec=5\n'
    units = Path('/etc/systemd/system')
    write(units / (service + '.service'), f'[Unit]\nDescription=Configured Laplace UCI transport\nAfter=network-online.target\n[Service]\n' + common + f'WorkingDirectory={state}\nExecStart={install}/current/laplace-uci-connect serve --configuration {config_path}\n[Install]\nWantedBy=multi-user.target\n', 0o644)
    write(units / (service + '-restart.path'), f'[Unit]\nDescription=Restart {service} when a deployment publishes a revision\n[Path]\nPathChanged={install}/.restart\n[Install]\nWantedBy=multi-user.target\n', 0o644)
    write(units / (service + '-restart.service'), f'[Unit]\nDescription=Restart {service} for a publication\n[Service]\nType=oneshot\nExecStart=/usr/bin/systemctl restart {service}.service\n', 0o644)
    run(['systemctl', 'daemon-reload'])
    run(['systemctl', 'enable', '--now', service + '-restart.path'])
    run(['systemctl', 'enable', service + '.service'])
    run(['systemctl', 'restart', service + '.service'])
    for _ in range(20):
        try:
            with urllib.request.urlopen(connector['listen'].rstrip('/') + '/health/live', timeout=2) as response:
                if response.status == 200:
                    break
        except OSError:
            time.sleep(.5)
    else:
        raise RuntimeError('Installed UCI listener failed its health request.')
    if c.get('nginx_server_files'):
        snippet = Path('/etc/nginx/laplace-mono/uci.location.conf')
        snippet.parent.mkdir(exist_ok=True, mode=0o755)
        previous = {Path(p): Path(p).read_bytes() for p in c['nginx_server_files']}
        old_snippet = snippet.read_bytes() if snippet.exists() else None
        try:
            upstream = connector['listen']
            if not re.fullmatch(r'http://127\.0\.0\.1:[0-9]+', upstream):
                raise ValueError('nginx requires an explicit loopback UCI listener.')
            write(snippet, f'location /uci/ {{\n    proxy_pass {upstream};\n    proxy_http_version 1.1;\n    proxy_set_header Upgrade $http_upgrade;\n    proxy_set_header Connection "upgrade";\n    proxy_buffering off;\n    proxy_read_timeout 3600s;\n}}\n', 0o644)
            include = '    include /etc/nginx/laplace-mono/*.location.conf;'
            for path, original in previous.items():
                text = original.decode()
                if include.strip() not in text:
                    text, count = re.subn(r'(server_name[^;]+;)', r'\1\n' + include, text)
                    if count != 1:
                        raise ValueError('Expected one declared server in ' + str(path))
                    write(path, text, 0o644)
            run(['nginx', '-t'])
            run(['systemctl', 'reload', 'nginx'])
        except BaseException:
            for path, original in previous.items():
                path.write_bytes(original)
            if old_snippet is None:
                snippet.unlink(missing_ok=True)
            else:
                snippet.write_bytes(old_snippet)
            raise
    write(state / 'installation.json', json.dumps({'revision': revision, 'service': service, 'listener': connector['listen'], 'profile_searches': 'not tested by installation'}), 0o640)
    entrypoint = Path(c['entrypoint'])
    if not entrypoint.is_absolute() or (entrypoint.exists() and not entrypoint.is_symlink()):
        raise ValueError('CLI entrypoint must be an absolute path that does not replace an existing regular file.')
    if entrypoint.is_symlink() and install.resolve() not in entrypoint.resolve().parents:
        raise ValueError('CLI entrypoint belongs to another installation.')
    candidate = entrypoint.with_name(entrypoint.name + '.new')
    if candidate.exists() or candidate.is_symlink():
        raise ValueError('CLI publication is already staged at ' + str(candidate))
    candidate.symlink_to(install / 'current' / 'laplace-uci-connect')
    os.replace(candidate, entrypoint)
    print('Installed ' + service + ' and ' + str(entrypoint) + '; host-local credentials verified and listener answered. Run verify for each engine profile.')


if __name__ == '__main__':
    main()
