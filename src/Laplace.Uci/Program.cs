using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Laplace.Uci;

try
{
    var parsed = UciCli.Parse(args);
    var command = parsed.Command;
    if (command == "help")
    {
        Console.WriteLine("laplace-uci-connect catalog|connect|verify|serve|--where [--config|--configuration|-C FILE] [--profile NAME]");
        Console.WriteLine("verify --endpoint WSS_URL checks a serving connector with this installation's server token.");
        Console.WriteLine("Configuration: --config/--configuration/-C, LAPLACE_UCI_CONFIG, then the user's Laplace/uci/configuration.json application-config file.");
        return 0;
    }
    var configSource = parsed.ConfigSource;
    var configurationPath = parsed.ConfigurationPath;
    if (command == "--where")
    {
        var exists = File.Exists(configurationPath);
        ConnectorConfiguration? loaded = exists ? ConnectorConfiguration.Read(configurationPath) : null;
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            implementation = "laplace-uci-connect",
            config_source = configSource,
            configuration = Path.GetFullPath(configurationPath),
            exists,
            listen = loaded?.Listen ?? "",
            profiles = loaded?.Profiles.Keys.ToArray() ?? [],
        }, new JsonSerializerOptions(ConnectorConfiguration.Json) { WriteIndented = true }));
        return 0;
    }
    var config = ConnectorConfiguration.Read(configurationPath);
    using var lifetime = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; lifetime.Cancel(); };
    if (command == "catalog")
    {
        Console.WriteLine(JsonSerializer.Serialize(config.Profiles.Select(p => new
        {
            id = p.Key, p.Value.Label, p.Value.Implementation, p.Value.Environment, p.Value.Knowledge, p.Value.Transport
        }), ConnectorConfiguration.Json));
        return 0;
    }
    if (command is "connect" or "verify")
    {
        var id = parsed.Profile!;
        var profile = config.Get(id);
        bool checkTables = profile.Variables.TryGetValue("LAPLACE_SYZYGY", out var tables) && !string.IsNullOrWhiteSpace(tables);
        if (command == "verify" && parsed.Endpoint is not null)
        {
            var endpoint = parsed.Endpoint;
            _ = ConnectorConfiguration.WebSocketEndpoint(endpoint, config.ServerTokenFile);
            profile = profile with { Transport="websocket", Endpoint=endpoint, TokenFile=config.ServerTokenFile,
                Executable=null, Release=null, EnvironmentFiles=[], Variables=[], WorkingDirectory=null };
        }
        await using var engine = await Connections.OpenAsync(profile, config.MaxLineBytes, lifetime.Token);
        if (command == "connect")
        {
            using var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false, true));
            using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false));
            await Connections.RelayAsync(new TextConnection(input, output, config.MaxLineBytes), engine, lifetime.Token);
        }
        else
        {
            lifetime.CancelAfter(TimeSpan.FromSeconds(120));
            var lines = new List<string>();
            var native = profile.Implementation == "laplace-mono" ? new NativeReadback(profile.Knowledge) : null;
            async Task<string> Until(string prefix)
            {
                while (await engine.ReceiveAsync(lifetime.Token) is { } line)
                {
                    native?.Observe(line);
                    if (line.StartsWith("info string ")) Console.Error.WriteLine(line);
                    if (line.StartsWith("option name UCI_Variant ") || line.StartsWith("id ") || line == "bestmove" || line.StartsWith("bestmove ") || line.StartsWith("info string providers")
                        || line.StartsWith("info string laplace database ") || line.StartsWith("info string laplace knowledge "))
                    {
                        if (lines.Count == 256) lines.RemoveAt(0);
                        lines.Add(line);
                    }
                    if (line == prefix || line.StartsWith(prefix + " ")) return line;
                }
                throw new IOException($"Engine closed before {prefix}.");
            }
            await engine.SendAsync("uci", lifetime.Token); await Until("uciok");
            async Task CheckReady()
            {
                await engine.SendAsync("isready", lifetime.Token);
                await Until("readyok");
                native?.Ready();
            }
            async Task CheckSearch(string position, bool endgame)
            {
                native?.BeginSearch();
                await engine.SendAsync(position, lifetime.Token);
                await engine.SendAsync("go depth 1", lifetime.Token);
                string move = UciCli.ValidateBestMove(await Until("bestmove"));
                native?.CheckMove(move, endgame);
            }
            await CheckReady();
            await engine.SendAsync("ucinewgame", lifetime.Token);
            await CheckReady();
            await CheckSearch("position startpos", false);
            if (native != null && checkTables)
                await CheckSearch("position fen 7k/8/8/8/8/4K3/2Q5/8 w - - 0 1", true);
            Console.WriteLine(JsonSerializer.Serialize(new { profile = id, profile.Implementation, profile.Environment,
                profile.Knowledge, profile.Transport, profile.Endpoint, verifiedUtc = DateTimeOffset.UtcNow, lines }, ConnectorConfiguration.Json));
        }
        return 0;
    }
    if (command != "serve") throw new ArgumentException("Unknown command.");
    _ = ConnectorConfiguration.Token(config.ServerTokenFile);
    var uri = new Uri(config.Listen);
    if (!uri.IsLoopback) throw new InvalidDataException("Bind the connector behind the installation's authenticated HTTPS ingress on loopback.");
    var builder = WebApplication.CreateBuilder();
    builder.WebHost.UseUrls(config.Listen);
    var app = builder.Build();
    app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(15), KeepAliveTimeout = TimeSpan.FromSeconds(15) });
    using var slots = new SemaphoreSlim(config.MaxSessions);
    var assemblyHash = UciCli.ComputeAssemblyHash();
    app.MapGet("/health/live", () => Results.Json(new { service = "laplace-uci", live = true, assembly_sha256 = assemblyHash }));
    app.Map("/uci/{profile}", async (HttpContext context, string profile) =>
    {
        var authorization = context.Request.Headers.Authorization.ToString();
        var expected = SHA256.HashData(Encoding.UTF8.GetBytes(ConnectorConfiguration.Token(config.ServerTokenFile)));
        var actual = SHA256.HashData(Encoding.UTF8.GetBytes(authorization.StartsWith("Bearer ", StringComparison.Ordinal) ? authorization[7..] : ""));
        if (!CryptographicOperations.FixedTimeEquals(actual, expected)) { context.Response.StatusCode = 401; return; }
        if (!context.WebSockets.IsWebSocketRequest) { context.Response.StatusCode = 400; return; }
        if (!config.Profiles.TryGetValue(profile, out var selected) || selected.Transport != "process") { context.Response.StatusCode = 404; return; }
        if (!await slots.WaitAsync(0, context.RequestAborted)) { context.Response.StatusCode = 429; return; }
        try
        {
            await using var engine = await Connections.OpenAsync(selected, config.MaxLineBytes, context.RequestAborted);
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            await using var peer = new WebSocketConnection(socket, config.MaxLineBytes);
            await Connections.RelayAsync(peer, engine, context.RequestAborted);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or OperationCanceledException or System.Net.WebSockets.WebSocketException)
        {
            app.Logger.LogWarning("UCI session ended for profile {Profile}: {Failure}", profile, ex.GetType().Name);
            context.Abort();
        }
        finally { slots.Release(); }
    });
    await app.RunAsync();
    return 0;
}
catch (Exception ex)
{
    // Transport errors can contain connection details; protocol stdout remains untouched.
    Console.Error.WriteLine($"laplace-uci-connect: {ex.GetType().Name}: {ex.Message}");
    return 1;
}
