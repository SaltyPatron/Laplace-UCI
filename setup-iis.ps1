#requires -Version 7
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Installation,[string]$SecretsFile,[switch]$Plan,[switch]$Verify,
      [string]$Package,[string[]]$VerifyProfile=@(),[switch]$Reload)
$ErrorActionPreference='Stop'
$c=Get-Content -LiteralPath $Installation -Raw | ConvertFrom-Json
function Write-Atomic([string]$Path,[string]$Value){[IO.File]::WriteAllText($Path+'.new',$Value);[IO.File]::Move($Path+'.new',$Path,$true)}
function Json($Value){ConvertTo-Json -InputObject $Value -Depth 20 -Compress}
function Connector-WebConfig([string]$State,[string]$HostDirectory,[string]$ReleaseDirectory){
    $arguments=[Security.SecurityElement]::Escape('serve --configuration "'+(Join-Path $c.directory 'connector.json')+'"')
    $executable=[Security.SecurityElement]::Escape([IO.Path]::GetRelativePath($HostDirectory,(Join-Path $ReleaseDirectory 'laplace-uci-connect.exe')))
    '<configuration><system.webServer><handlers><add name="aspNetCore" path="*" verb="*" modules="AspNetCoreModuleV2" resourceType="Unspecified" /></handlers><aspNetCore processPath="'+$executable+'" arguments="'+$arguments+'" hostingModel="inprocess" stdoutLogEnabled="true" stdoutLogFile="'+[Security.SecurityElement]::Escape((Join-Path $State 'logs/iis'))+'" /></system.webServer></configuration>'
}
if($Package -and ($Verify -or $SecretsFile)){throw '-Package publishes an installed connector; do not combine it with provisioning.'}
if($Reload -and -not $Package){throw '-Reload applies to prepared package publication.'}
foreach($name in 'directory','publish','engine') {
    if(-not [IO.Path]::IsPathFullyQualified($c.$name)){throw "Declare an absolute $name path."}
}
if($c.host -ne $env:COMPUTERNAME.ToLowerInvariant()){throw 'The UCI installation belongs to another host.'}
if($c.site -notmatch '^[a-zA-Z0-9-]+$' -or $c.hostname -notmatch '^[a-zA-Z0-9.-]+$'){throw 'Invalid IIS identity.'}
if([IO.Path]::GetFullPath($c.directory).TrimEnd('\') -eq [IO.Path]::GetPathRoot($c.directory).TrimEnd('\')){throw 'The installation directory must not be a volume root.'}
if($Plan){$c|ConvertTo-Json -Depth 12;return}
if(-not $Verify -and -not $Package){
    if($c.windows_sid -notmatch '^S-1-5-21-(?:\d+-){3}\d+$'){throw 'Declare the Windows operator SID so non-elevated maintenance retains access.'}
    $null=[Security.Principal.SecurityIdentifier]::new($c.windows_sid)
}
function Test-InstalledEndpoint([string]$AssemblyHash) {
    $uri='https://'+$c.hostname+'/health/live'
    for($attempt=1;$attempt -le 3;$attempt++){
        try{
            $response=Invoke-WebRequest $uri -ConnectionTimeoutSeconds 15 -OperationTimeoutSeconds 15 -MaximumRedirection 0
            $health=$response.Content|ConvertFrom-Json
            if($response.StatusCode -ne 200 -or $health.service -ne 'laplace-uci' -or $health.live -ne $true){throw 'The endpoint did not identify a live Laplace UCI service.'}
            if($AssemblyHash -and $health.assembly_sha256 -cne $AssemblyHash){throw 'The serving UCI assembly differs from the selected package.'}
            Write-Host "Verified $uri through normal DNS and certificate validation."
            return
        }catch{
            if($attempt -eq 3){throw "HTTPS verification failed for $uri after three attempts: $($_.Exception.Message) Installed files are retained. After correcting DNS or service startup, rerun this script with -Installation and -Verify without elevation; use connector verify to check the engine."}
            Write-Warning "HTTPS verification attempt $attempt failed: $($_.Exception.Message) Retrying in two seconds."
            Start-Sleep -Seconds 2
        }
    }
}
function Restart-UciPool([string]$Web) {
    $offline=Join-Path $Web 'app_offline.htm'
    $origin='https://'+$c.hostname
    $token='laplace-uci-restart-'+[Guid]::NewGuid().ToString('N')
    $marker="<!doctype html><html><body>UCI connector restarting. <!-- $token --></body></html>"
    $markerStream=$null;$created=$false;$observed=$false
    try {
        $markerStream=[IO.File]::Open($offline,'CreateNew','Write','Read')
        $created=$true
        $bytes=[Text.Encoding]::UTF8.GetBytes($marker)
        $markerStream.Write($bytes,0,$bytes.Length)
        $markerStream.Flush($true)
        $markerStream.Dispose()
        $markerStream=$null
        for($attempt=0;$attempt -lt 15;$attempt++){
            $response=Invoke-WebRequest $origin -NoProxy -SkipHttpErrorCheck -TimeoutSec 10
            $body=if($response.Content -is [byte[]]){[Text.Encoding]::UTF8.GetString($response.Content)}else{[string]$response.Content}
            if($body.Contains($token)){$observed=$true;break}
            Start-Sleep -Milliseconds 200
        }
        if(-not $observed){throw 'IIS did not serve the restart marker; the selected UCI endpoint has not confirmed the restart.'}
    }finally{
        if($markerStream){$markerStream.Dispose()}
        if($created){
            if([IO.File]::ReadAllText($offline) -cne $marker){throw 'The offline marker changed during restart; it was preserved for inspection.'}
            Remove-Item -LiteralPath $offline -ErrorAction Stop
        }
    }
}
if($Verify){Test-InstalledEndpoint;return}
if($Package){
    $publication=[IO.File]::Open((Join-Path $c.directory '.publication.lock'),'OpenOrCreate','ReadWrite','None')
    try{
    $Package=[IO.Path]::GetFullPath($Package)
    $program=Join-Path $Package 'laplace-uci-connect.exe'
    if(-not(Test-Path -LiteralPath $program -PathType Leaf)){throw 'The prepared package has no UCI connector.'}
    $files=@(Get-ChildItem -LiteralPath $Package -Recurse -File|Where-Object Name -NotIn @('web.config','uci-package.json')|Sort-Object FullName)
    if(@($files|Where-Object {$_.Attributes -band [IO.FileAttributes]::ReparsePoint}).Count){throw 'A UCI package must contain regular files.'}
    $entries=@($files|ForEach-Object {[IO.Path]::GetRelativePath($Package,$_.FullName).Replace('\','/')+':'+(Get-FileHash -LiteralPath $_.FullName).Hash.ToLowerInvariant()})
    $revision=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($entries -join "`n"))).ToLowerInvariant()
    $configuration=Join-Path $c.directory 'connector.json'
    & $program catalog --configuration $configuration|Out-Null
    if($LASTEXITCODE){throw 'The candidate connector rejected the installed configuration.'}
    foreach($profile in $VerifyProfile){
        & $program verify --configuration $configuration --profile $profile
        if($LASTEXITCODE){throw "Candidate UCI engine verification failed: $profile"}
    }
    $web=Join-Path $c.directory ('releases/'+$revision)
    if(-not(Test-Path -LiteralPath $web)){
        $null=New-Item -ItemType Directory -Path $web
        Copy-Item -Path (Join-Path $Package '*') -Destination $web -Recurse
    }
    foreach($file in $files){
        $target=Join-Path $web ([IO.Path]::GetRelativePath($Package,$file.FullName))
        if(-not(Test-Path -LiteralPath $target -PathType Leaf) -or (Get-FileHash -LiteralPath $target).Hash -cne (Get-FileHash -LiteralPath $file.FullName).Hash){throw 'The installed UCI release differs from its prepared bytes.'}
    }
    $manifest=[ordered]@{schema='laplace.uci-package/v1';revision=$revision;files=@($files|ForEach-Object {
        [ordered]@{path=[IO.Path]::GetRelativePath($Package,$_.FullName).Replace('\','/');sha256=(Get-FileHash -LiteralPath $_.FullName).Hash.ToLowerInvariant()}
    })}
    $manifestPath=Join-Path $web 'uci-package.json';$manifestJson=Json $manifest
    if(-not(Test-Path -LiteralPath $manifestPath) -or [IO.File]::ReadAllText($manifestPath) -cne $manifestJson){Write-Atomic $manifestPath $manifestJson}
    $assemblyHash=(Get-FileHash -LiteralPath (Join-Path $web 'laplace-uci-connect.dll')).Hash.ToLowerInvariant()
    $hostDirectory=[IO.Path]::GetFullPath($(if($c.host_directory){$c.host_directory}else{$c.publish}))
    $root=[IO.Path]::GetFullPath($c.directory).TrimEnd('\','/')+[IO.Path]::DirectorySeparatorChar
    if(-not $hostDirectory.StartsWith($root,[StringComparison]::OrdinalIgnoreCase) -or
        -not(Test-Path -LiteralPath $hostDirectory -PathType Container) -or
        ((Get-Item -LiteralPath $hostDirectory -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)){
        throw 'The provisioned UCI host must be a real directory within this installation.'
    }
    $webConfig=Join-Path $hostDirectory 'web.config'
    if(-not(Test-Path -LiteralPath $webConfig -PathType Leaf)){throw 'Run the one-time UCI IIS setup before publishing.'}
    $previous=[IO.File]::ReadAllText($webConfig)
    $desired=Connector-WebConfig (Join-Path $c.directory 'state') $hostDirectory $web
    $changed=$previous -cne $desired
    try{
        if($changed){Write-Atomic $webConfig $desired}
        if($changed -or $Reload){Restart-UciPool $hostDirectory}
        Test-InstalledEndpoint $assemblyHash
        foreach($profile in $VerifyProfile){
            & (Join-Path $web 'laplace-uci-connect.exe') verify --configuration $configuration --profile $profile --endpoint ('wss://'+$c.hostname+'/uci/'+$profile)
            if($LASTEXITCODE){throw "Serving UCI engine verification failed: $profile"}
        }
        $c.revision=$revision;$c.publish=$web
        $c|Add-Member host_directory $hostDirectory -Force
        Write-Atomic (Join-Path $c.directory 'agent/installation.json') (Json $c)
        [ordered]@{revision=$revision;release=$web;activation=$(if($changed -or $Reload){'restarted'}else{'reused'});profiles=$VerifyProfile}|ConvertTo-Json -Depth 5
    }catch{
        if($changed){Write-Atomic $webConfig $previous;Restart-UciPool $hostDirectory}
        throw
    }
    }finally{$publication.Dispose()}
    return
}
$principal=[Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
if(-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)){throw 'IIS, machine certificate and service installation require an elevated setup operation.'}
$root=$c.directory;$private=Join-Path $root 'agent';$state=Join-Path $root 'state';$web=Join-Path $root ('releases/'+$c.revision);$hostDirectory=Join-Path $root 'web'
foreach($legacyService in @('laplace-mono-uci-credentials',($c.site+'-credentials')) | Select-Object -Unique){
    $svc=Get-Service -Name $legacyService -ErrorAction SilentlyContinue
    if($svc){
        if($svc.Status -ne 'Stopped'){Stop-Service -Name $legacyService -Force -ErrorAction SilentlyContinue}
        & sc.exe delete $legacyService 2>&1 | Out-Null
    }
}
foreach($legacyFile in 'agent.hcl','role-id','secret-id','role_id','secret_id','enrollment.json'){
    $candidate=Join-Path $private $legacyFile
    if(Test-Path -LiteralPath $candidate -PathType Leaf){Remove-Item -LiteralPath $candidate -Force}
}
Add-Type -Path "$env:windir/System32/inetsrv/Microsoft.Web.Administration.dll"
$engineDirectory=Split-Path -Parent $c.engine
if($c.engine_directory){
    $engineDirectory=[IO.Path]::GetFullPath($c.engine_directory)
    if(-not [IO.Path]::IsPathFullyQualified($c.engine_directory) -or -not(Test-Path -LiteralPath $engineDirectory -PathType Container) -or
        $engineDirectory.TrimEnd('\') -eq [IO.Path]::GetPathRoot($engineDirectory).TrimEnd('\') -or
        -not [IO.Path]::GetFullPath($c.engine).StartsWith($engineDirectory.TrimEnd('\')+'\',[StringComparison]::OrdinalIgnoreCase)){
        throw 'engine_directory must be an existing absolute runtime directory containing the declared engine, not a volume root.'
    }
}
foreach($p in @($c.publish,$c.engine)){if(-not(Test-Path -LiteralPath $p)){throw "Missing installation input: $p"}}
foreach($path in $c.read_paths){
    if(-not [IO.Path]::IsPathFullyQualified($path) -or -not(Test-Path -LiteralPath $path) -or
        [IO.Path]::GetFullPath($path).TrimEnd('\') -eq [IO.Path]::GetPathRoot($path).TrimEnd('\')){
        throw 'read_paths must identify existing public runtime files/directories, not volume roots.'
    }
}
if($c.revision -notmatch '^[a-f0-9]{7,64}$'){throw 'Declare the published connector revision.'}
foreach($p in @($root,$private,$state,$web,$hostDirectory)){[void](New-Item -ItemType Directory -Path $p -Force)}
function Protect-Directory([string]$Path,[bool]$AllowPool,[bool]$Writable){
    $acl=Get-Acl -LiteralPath $Path;$acl.SetAccessRuleProtection($true,$false)
    foreach($rule in @($acl.Access)){[void]$acl.RemoveAccessRuleSpecific($rule)}
    foreach($sid in @('S-1-5-18','S-1-5-32-544',$c.windows_sid)){$acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new([Security.Principal.SecurityIdentifier]::new($sid),'FullControl','ContainerInherit,ObjectInherit','None','Allow'))}
    if($AllowPool){$rights=if($Writable){'Modify'}else{'ReadAndExecute'};$acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(('IIS APPPOOL\'+$c.site),$rights,'ContainerInherit,ObjectInherit','None','Allow'))}
    [IO.FileSystemAclExtensions]::SetAccessControl([IO.DirectoryInfo]::new($Path),$acl)
}
$appcmd=Join-Path $env:windir 'System32/inetsrv/appcmd.exe'
if(-not ((& $appcmd list module /name:AspNetCoreModuleV2 2>$null)-match 'AspNetCoreModuleV2')){throw 'Install the ASP.NET Core 10 Hosting Bundle before UCI setup.'}
if((Get-WindowsOptionalFeature -Online -FeatureName IIS-WebSockets).State -ne 'Enabled'){$null=Enable-WindowsOptionalFeature -Online -FeatureName IIS-WebSockets -All -NoRestart}
$manager=[Microsoft.Web.Administration.ServerManager]::new()
try{
    $pool=$manager.ApplicationPools[$c.site]
    if(-not $pool){$pool=$manager.ApplicationPools.Add($c.site)}
    $pool.ManagedRuntimeVersion='';$pool.ProcessModel.IdentityType=[Microsoft.Web.Administration.ProcessModelIdentityType]::ApplicationPoolIdentity
    $pool.StartMode=[Microsoft.Web.Administration.StartMode]::AlwaysRunning
    $pool.ProcessModel.IdleTimeout=[TimeSpan]::Zero
    $pool.Recycling.PeriodicRestart.Time=[TimeSpan]::Zero
    $site=$manager.Sites[$c.site]
    if(-not $site){$site=$manager.Sites.Add($c.site,'https',('*:443:'+$c.hostname),$hostDirectory);$site.ServerAutoStart=$false}
    elseif(@($site.Bindings|Where-Object BindingInformation -NE ('*:443:'+$c.hostname)).Count){throw 'Existing IIS site bindings differ from this declaration.'}
    $site.Applications['/'].ApplicationPoolName=$c.site
    $anonymous=$manager.GetApplicationHostConfiguration().GetSection('system.webServer/security/authentication/anonymousAuthentication',$c.site)
    $anonymous['enabled']=$true;$anonymous['userName']=''
    $manager.CommitChanges()
}finally{$manager.Dispose()}
Protect-Directory $root $true $false
Protect-Directory $private $false $false
Protect-Directory $state $true $false
$engineAcl=Get-Acl -LiteralPath $engineDirectory
$engineAcl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(('IIS APPPOOL\'+$c.site),'ReadAndExecute','ContainerInherit,ObjectInherit','None','Allow'))
[IO.FileSystemAclExtensions]::SetAccessControl([IO.DirectoryInfo]::new($engineDirectory),$engineAcl)
foreach($path in $c.read_paths){
    $acl=Get-Acl -LiteralPath $path
    $inheritance=if(Test-Path -LiteralPath $path -PathType Container){'ContainerInherit,ObjectInherit'}else{'None'}
    $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(('IIS APPPOOL\'+$c.site),'ReadAndExecute',$inheritance,'None','Allow'))
    Set-Acl -LiteralPath $path -AclObject $acl
}
$logs=Join-Path $state 'logs';[void](New-Item -ItemType Directory -Path $logs -Force);Protect-Directory $logs $true $true
if(Test-Path (Join-Path $web 'laplace-uci-connect.exe')){
    foreach($file in Get-ChildItem $c.publish -Recurse -File | Where-Object Name -NE 'web.config'){
        $relative=[IO.Path]::GetRelativePath($c.publish,$file.FullName);$target=Join-Path $web $relative
        if(-not(Test-Path $target) -or (Get-FileHash $target).Hash -ne (Get-FileHash $file.FullName).Hash){throw 'Published bytes differ from the installed connector revision; declare a new revision.'}
    }
}else{Copy-Item -Path (Join-Path $c.publish '*') -Destination $web -Recurse -Force}
Write-Atomic (Join-Path $root 'connector.json') (Json $c.connector)
Write-Atomic (Join-Path $root 'postgres-root.crt') $c.database_certificate
if($SecretsFile){
    $candidate=Get-Content -LiteralPath $SecretsFile -Raw|ConvertFrom-Json
    if($candidate.runtime.server_token -notmatch '^[a-f0-9]{64}$' -or -not $candidate.runtime.engine_env){throw 'UCI runtime credential fields are missing.'}
    Write-Atomic (Join-Path $state 'server.token') $candidate.runtime.server_token
    Write-Atomic (Join-Path $state 'engine.env') $candidate.runtime.engine_env
} else {
    foreach($req in 'server.token','engine.env'){
        if(-not(Test-Path -LiteralPath (Join-Path $state $req) -PathType Leaf)){throw "Missing host-local UCI credential file: $state\$req"}
    }
}
$c.publish=$web
$c|Add-Member host_directory $hostDirectory -Force
Write-Atomic (Join-Path $private 'installation.json') (Json $c)
Copy-Item -LiteralPath $PSCommandPath -Destination (Join-Path $private 'setup-iis.ps1') -Force
Write-Atomic (Join-Path $hostDirectory 'web.config') (Connector-WebConfig $state $hostDirectory $web)
$manager=[Microsoft.Web.Administration.ServerManager]::new()
try{$manager.Sites[$c.site].Applications['/'].VirtualDirectories['/'].PhysicalPath=$hostDirectory;$manager.Sites[$c.site].ServerAutoStart=$true;$manager.CommitChanges()}finally{$manager.Dispose()}
if($c.remote_clients){
    if(Get-NetFirewallRule -Name $c.site -ErrorAction SilentlyContinue){Get-NetFirewallRule -Name $c.site | Get-NetFirewallAddressFilter | Set-NetFirewallAddressFilter -RemoteAddress $c.remote_clients}
    else{New-NetFirewallRule -Name $c.site -DisplayName 'Laplace UCI private HTTPS' -Direction Inbound -Action Allow -Protocol TCP -LocalPort 443 -RemoteAddress $c.remote_clients | Out-Null}
}
& $appcmd start apppool /apppool.name:$($c.site) 2>$null|Out-Null
& $appcmd start site /site.name:$($c.site) 2>$null|Out-Null
Test-InstalledEndpoint
Write-Host "Installed https://$($c.hostname) with host-local credentials and a verified machine certificate. Run connector verify for each declared profile."
