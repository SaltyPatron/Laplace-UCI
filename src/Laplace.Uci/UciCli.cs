using System.Security.Cryptography;

namespace Laplace.Uci;

public sealed record UciCliOptions(
    string Command,
    string ConfigSource,
    string ConfigurationPath,
    string? Profile,
    string? Endpoint);

public static class UciCli
{
    public static UciCliOptions Parse(string[] args, Func<string, string?>? getEnv = null)
    {
        getEnv ??= Environment.GetEnvironmentVariable;
        var command = args.FirstOrDefault() ?? "help";
        if (command == "help")
        {
            if (args.Length > 1) throw new ArgumentException($"Unexpected argument for help: {args[1]}");
            return new UciCliOptions("help", "none", "", null, null);
        }
        if (command is not ("--where" or "catalog" or "connect" or "verify" or "serve"))
            throw new ArgumentException($"Unknown command: {command}");

        string? cliConfig = null;
        string? profile = null;
        string? endpoint = null;
        bool whereFlag = command == "--where";

        for (int i = 1; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg is "--configuration" or "--config" or "-C")
            {
                if (cliConfig is not null) throw new ArgumentException($"Duplicate configuration option: {arg}");
                if (i + 1 >= args.Length) throw new ArgumentException($"Missing {arg}.");
                cliConfig = args[++i];
            }
            else if (arg == "--where")
            {
                whereFlag = true;
            }
            else if (arg == "--profile")
            {
                if (command is not ("connect" or "verify"))
                    throw new ArgumentException($"Option --profile is not supported with {command}.");
                if (profile is not null) throw new ArgumentException("Duplicate option: --profile.");
                if (i + 1 >= args.Length) throw new ArgumentException("Missing --profile.");
                profile = args[++i];
            }
            else if (arg == "--endpoint")
            {
                if (command != "verify")
                    throw new ArgumentException($"Option --endpoint is only supported with verify, not {command}.");
                if (endpoint is not null) throw new ArgumentException("Duplicate option: --endpoint.");
                if (i + 1 >= args.Length) throw new ArgumentException("Missing --endpoint.");
                endpoint = args[++i];
            }
            else
            {
                throw new ArgumentException($"Unknown argument: {arg}");
            }
        }

        string effectiveCommand = whereFlag ? "--where" : command;
        if (effectiveCommand is "connect" or "verify" && string.IsNullOrWhiteSpace(profile))
            throw new ArgumentException("Missing --profile.");

        string configSource;
        string configurationPath;
        if (cliConfig is not null)
        {
            configSource = "cli";
            configurationPath = cliConfig;
        }
        else if (getEnv("LAPLACE_UCI_CONFIG") is { Length: > 0 } envCfg)
        {
            configSource = "env";
            configurationPath = envCfg;
        }
        else
        {
            configSource = "default";
            configurationPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Laplace", "uci", "configuration.json");
        }

        return new UciCliOptions(effectiveCommand, configSource, configurationPath, profile, endpoint);
    }

    public static string ValidateBestMove(string? line)
    {
        if (string.IsNullOrWhiteSpace(line) || !line.StartsWith("bestmove ", StringComparison.Ordinal))
            throw new IOException("Engine produced no move from the initial position.");
        var rest = line["bestmove ".Length..].Trim();
        if (rest.Length == 0)
            throw new IOException("Engine produced no move from the initial position.");
        int space = rest.IndexOf(' ');
        string move = space >= 0 ? rest[..space] : rest;
        if (move.Length == 0 || move is "0000" or "(none)")
            throw new IOException("Engine produced no move from the initial position.");
        return move;
    }

    public static string ComputeAssemblyHash()
    {
        string? candidate = typeof(ConnectorConfiguration).Assembly.Location;
        if (string.IsNullOrEmpty(candidate) || !File.Exists(candidate))
            candidate = Environment.ProcessPath;
        if (string.IsNullOrEmpty(candidate) || !File.Exists(candidate))
            candidate = Path.Combine(AppContext.BaseDirectory, "laplace-uci-connect.dll");
        if (!File.Exists(candidate))
            throw new FileNotFoundException("Unable to locate connector binary for assembly hash.", candidate);
        return Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(candidate)));
    }
}
