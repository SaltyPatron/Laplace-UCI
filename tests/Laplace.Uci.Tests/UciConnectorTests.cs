using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Laplace.Uci;
using Xunit;

namespace Laplace.Uci.Tests;

public sealed class UciConnectorTests
{
    private sealed class ChannelUciConnection : IUciConnection
    {
        private readonly Channel<string> _incoming;
        private readonly Channel<string> _outgoing;

        public ChannelUciConnection(Channel<string> incoming, Channel<string> outgoing)
        {
            _incoming = incoming;
            _outgoing = outgoing;
        }

        public ValueTask SendAsync(string line, CancellationToken ct) =>
            _outgoing.Writer.WriteAsync(line, ct);

        public async ValueTask<string?> ReceiveAsync(CancellationToken ct)
        {
            try
            {
                return await _incoming.Reader.ReadAsync(ct);
            }
            catch (ChannelClosedException)
            {
                return null;
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public void Parse_RejectsUnknownFlagsAndEndpointOnConnect()
    {
        Assert.Throws<ArgumentException>(() => UciCli.Parse(["connect", "--profile", "p1", "--unknown"]));
        Assert.Throws<ArgumentException>(() => UciCli.Parse(["connect", "--profile", "p1", "--endpoint", "wss://example.com/uci/p1"]));
        Assert.Throws<ArgumentException>(() => UciCli.Parse(["catalog", "--profile", "p1"]));
        Assert.Throws<ArgumentException>(() => UciCli.Parse(["bogus"]));
        Assert.Throws<ArgumentException>(() => UciCli.Parse(["connect"]));
        Assert.Throws<ArgumentException>(() => UciCli.Parse(["verify", "--profile", "p1", "--endpoint"]));
    }

    [Fact]
    public void Parse_AcceptsValidCommandsAndConfigPrecedence()
    {
        var verify = UciCli.Parse(
            ["verify", "-C", "custom.json", "--profile", "p1", "--endpoint", "wss://example.com/uci/p1"],
            _ => "env.json");
        Assert.Equal("verify", verify.Command);
        Assert.Equal("cli", verify.ConfigSource);
        Assert.Equal("custom.json", verify.ConfigurationPath);
        Assert.Equal("p1", verify.Profile);
        Assert.Equal("wss://example.com/uci/p1", verify.Endpoint);

        var env = UciCli.Parse(["catalog"], name => name == "LAPLACE_UCI_CONFIG" ? "env.json" : null);
        Assert.Equal("env", env.ConfigSource);
        Assert.Equal("env.json", env.ConfigurationPath);

        var help = UciCli.Parse([]);
        Assert.Equal("help", help.Command);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("bestmove")]
    [InlineData("bestmove   ")]
    [InlineData("bestmove 0000")]
    [InlineData("bestmove (none)")]
    [InlineData("bestmove 0000 ponder e7e5")]
    [InlineData("info depth 1")]
    public void ValidateBestMove_RejectsMissingOrEmptyMoves(string? line)
    {
        Assert.Throws<IOException>(() => UciCli.ValidateBestMove(line));
    }

    [Theory]
    [InlineData("bestmove e2e4", "e2e4")]
    [InlineData("bestmove e2e4 ponder e7e5", "e2e4")]
    [InlineData("bestmove a7a8q", "a7a8q")]
    public void ValidateBestMove_AcceptsValidMoves(string line, string expected)
    {
        Assert.Equal(expected, UciCli.ValidateBestMove(line));
    }

    [Fact]
    public void Configuration_ValidatesProfilesTokensAndEndpoints()
    {
        var dir = Directory.CreateTempSubdirectory("laplace-uci-test-");
        try
        {
            var tokenPath = Path.Combine(dir.FullName, "token.txt");
            var goodToken = new string('a', 40);
            File.WriteAllText(tokenPath, goodToken + "\n");
            Assert.Equal(goodToken, ConnectorConfiguration.Token(tokenPath));

            var shortToken = Path.Combine(dir.FullName, "short.txt");
            File.WriteAllText(shortToken, "short");
            Assert.Throws<InvalidDataException>(() => ConnectorConfiguration.Token(shortToken));

            Assert.Equal(new Uri("ws://127.0.0.1:5192/uci/p1"),
                ConnectorConfiguration.WebSocketEndpoint("ws://127.0.0.1:5192/uci/p1", tokenPath));
            Assert.Throws<InvalidDataException>(() =>
                ConnectorConfiguration.WebSocketEndpoint("ws://example.com/uci/p1", tokenPath));
            Assert.Throws<InvalidDataException>(() =>
                ConnectorConfiguration.WebSocketEndpoint("wss://example.com/uci/p1?x=1", tokenPath));

            var cfgPath = Path.Combine(dir.FullName, "config.json");
            File.WriteAllText(cfgPath, JsonSerializer.Serialize(new
            {
                version = 1,
                listen = "http://127.0.0.1:5192",
                serverTokenFile = tokenPath,
                maxSessions = 2,
                maxLineBytes = 4096,
                profiles = new Dictionary<string, object>
                {
                    ["good_proc"] = new
                    {
                        label = "Local",
                        implementation = "laplace",
                        environment = "dev",
                        knowledge = "std",
                        transport = "process",
                        executable = "laplace.exe"
                    },
                    ["good_ws"] = new
                    {
                        label = "Remote",
                        implementation = "laplace",
                        environment = "prod",
                        knowledge = "std",
                        transport = "websocket",
                        endpoint = "wss://example.com/uci/good_proc",
                        tokenFile = tokenPath
                    }
                }
            }));
            var cfg = ConnectorConfiguration.Read(cfgPath);
            Assert.Equal(2, cfg.Profiles.Count);
            Assert.Equal("laplace.exe", cfg.Get("good_proc").ResolveExecutable());
            Assert.Throws<InvalidDataException>(() => cfg.Get("missing"));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RelayAsync_ForwardsBothDirectionsAndStopsOnQuit()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var leftIn = Channel.CreateUnbounded<string>();
        var leftOut = Channel.CreateUnbounded<string>();
        var rightIn = Channel.CreateUnbounded<string>();
        var rightOut = Channel.CreateUnbounded<string>();

        var left = new ChannelUciConnection(leftIn, leftOut);
        var right = new ChannelUciConnection(rightIn, rightOut);

        var relay = Connections.RelayAsync(left, right, cts.Token);

        await leftIn.Writer.WriteAsync("uci", cts.Token);
        Assert.Equal("uci", await rightOut.Reader.ReadAsync(cts.Token));

        await rightIn.Writer.WriteAsync("uciok", cts.Token);
        Assert.Equal("uciok", await leftOut.Reader.ReadAsync(cts.Token));

        await leftIn.Writer.WriteAsync("quit", cts.Token);
        Assert.Equal("quit", await rightOut.Reader.ReadAsync(cts.Token));

        leftIn.Writer.Complete();
        rightIn.Writer.Complete();
        await relay;
    }

    [Fact]
    public async Task TextConnection_EnforcesLineLimitAndRejectsEmbeddedCrLf()
    {
        var oversized = new string('x', 2000) + "\n";
        var tc = new TextConnection(new StringReader(oversized), new StringWriter(), maxLineBytes: 1024);
        await Assert.ThrowsAsync<InvalidDataException>(() => tc.ReceiveAsync(CancellationToken.None).AsTask());

        var tc2 = new TextConnection(new StringReader(""), new StringWriter(), maxLineBytes: 1024);
        await Assert.ThrowsAsync<InvalidDataException>(() => tc2.SendAsync("a\nb", CancellationToken.None).AsTask());
    }

    [Fact]
    public void ComputeAssemblyHash_Returns64LowerHex()
    {
        var h = UciCli.ComputeAssemblyHash();
        Assert.Equal(64, h.Length);
        Assert.All(h, c => Assert.True(char.IsAsciiHexDigitLower(c)));
    }

    [Fact]
    public async Task Serve_EnforcesAuthHttpStatusAndHealth()
    {
        var dir = Directory.CreateTempSubdirectory("laplace-uci-serve-");
        System.Diagnostics.Process? proc = null;
        try
        {
            int port;
            using (var l = new TcpListener(IPAddress.Loopback, 0))
            {
                l.Start();
                port = ((IPEndPoint)l.LocalEndpoint).Port;
            }
            var token = new string('t', 48);
            var tokenPath = Path.Combine(dir.FullName, "token.txt");
            File.WriteAllText(tokenPath, token);
            var cfgPath = Path.Combine(dir.FullName, "config.json");
            File.WriteAllText(cfgPath, JsonSerializer.Serialize(new
            {
                version = 1,
                listen = $"http://127.0.0.1:{port}",
                serverTokenFile = tokenPath,
                maxSessions = 1,
                maxLineBytes = 4096,
                profiles = new Dictionary<string, object>
                {
                    ["ws_only"] = new
                    {
                        label = "WS",
                        implementation = "laplace",
                        environment = "test",
                        knowledge = "std",
                        transport = "websocket",
                        endpoint = "wss://example.com/uci/x",
                        tokenFile = tokenPath
                    }
                }
            }));

            var dllPath = typeof(ConnectorConfiguration).Assembly.Location;
            var exeName = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
            var candidateHost = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "..", "..", "..", exeName));
            var dotnetHost = File.Exists(candidateHost) ? candidateHost : "dotnet";
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var stderr = new StringBuilder();
            proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(dotnetHost)
            {
                ArgumentList = { dllPath, "serve", "--config", cfgPath },
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            });
            Assert.NotNull(proc);
            proc.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (stderr) stderr.AppendLine(e.Data); };
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(5) };
            HttpResponseMessage? health = null;
            for (int attempt = 0; attempt < 50; attempt++)
            {
                if (proc.HasExited)
                    throw new InvalidOperationException($"laplace-uci-connect exited ({proc.ExitCode}): {stderr}");
                try
                {
                    health = await http.GetAsync("/health/live", cts.Token);
                    if (health.IsSuccessStatusCode) break;
                }
                catch (HttpRequestException) { }
                await Task.Delay(100, cts.Token);
            }
            Assert.NotNull(health);
            Assert.Equal(HttpStatusCode.OK, health!.StatusCode);

            // Missing auth -> 401
            var r401 = await http.GetAsync("/uci/ws_only", cts.Token);
            Assert.Equal(HttpStatusCode.Unauthorized, r401.StatusCode);

            // Auth without WebSocket upgrade -> 400
            using var req400 = new HttpRequestMessage(HttpMethod.Get, "/uci/ws_only");
            req400.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var r400 = await http.SendAsync(req400, cts.Token);
            Assert.Equal(HttpStatusCode.BadRequest, r400.StatusCode);

            // WebSocket upgrade to non-process profile -> 404
            using var ws = new ClientWebSocket();
            ws.Options.SetRequestHeader("Authorization", "Bearer " + token);
            var wsEx = await Assert.ThrowsAsync<WebSocketException>(() =>
                ws.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/uci/ws_only"), cts.Token));
            Assert.Contains("404", wsEx.Message);
        }
        finally
        {
            if (proc is not null && !proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
                using var exitCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { await proc.WaitForExitAsync(exitCts.Token); } catch (OperationCanceledException) { }
            }
            proc?.Dispose();
            dir.Delete(recursive: true);
        }
    }
}
