using System.Data.Common;
using Xunit;

namespace Laplace.Uci.Tests;

public class NativeReadbackTests
{
    const string Identity = "info string laplace database {\"Cluster\":\"123\",\"Database\":\"laplace\"}";
    const string Variation = "info depth 1 score cp 12 nodes 20 time 12 pv e2e4";
    const string Provider = "info string providers native=trajectory+frechet syzygy_wdl=0 from_syzygy=False db_probes=2";

    [Theory]
    [InlineData("Database=old")]
    [InlineData("Initial Catalog=old;Database=old")]
    [InlineData("dbname=old")]
    [InlineData("")]
    public void ProfileSelectsOnlyTheDatabase(string old)
    {
        string original = "Host=/tmp;Port=5432;Username=reader;Password=\"a;Database=untouched; b\";" + old;
        string bound = ProcessConnection.BindDatabase(original, "laplace");
        var parsed = new DbConnectionStringBuilder { ConnectionString = bound };
        Assert.Equal("laplace", parsed["Database"]);
        Assert.Equal("a;Database=untouched; b", parsed["Password"]);
        Assert.Equal("/tmp", parsed["Host"]);
        Assert.Equal("5432", parsed["Port"]);
        Assert.Equal("reader", parsed["Username"]);
        Assert.Equal(5, parsed.Count);
        Assert.Equal(bound, ProcessConnection.BindDatabase(bound, "laplace"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(";;")]
    [InlineData("Password=\"broken")]
    public void MissingAndMalformedCredentialsAreRejectedWithoutEcho(string? credential)
    {
        var error = Assert.Throws<InvalidDataException>(() => ProcessConnection.BindDatabase(credential, "laplace"));
        Assert.DoesNotContain("broken", error.Message);
    }

    [Theory]
    [InlineData("laplace", "hart-server/laplace", true)]
    [InlineData("laplace", "hart-server/laplace-mono", false)]
    [InlineData("laplace;Host=other", "hart-server/laplace;Host=other", false)]
    public void ProfileChecksKnowledgeBeforeOpeningProcess(string database, string knowledge, bool valid)
    {
        var path = Path.GetTempFileName();
        try
        {
            var profile = new EngineProfile
            {
                Label = "Test", Environment = "staging", Implementation = "laplace-mono",
                Transport = "process", Executable = "unused", Knowledge = knowledge,
                SubstrateDatabase = database
            };
            var config = new ConnectorConfiguration { Profiles = { ["local"] = profile } };
            File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(config, ConnectorConfiguration.Json));
            if (valid) Assert.Equal(database, ConnectorConfiguration.Read(path).Get("local").SubstrateDatabase);
            else Assert.Throws<InvalidDataException>(() => ConnectorConfiguration.Read(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void EachReadinessFenceNeedsTheSameObservedDatabase()
    {
        var state = new NativeReadback("host/laplace");
        Assert.Throws<IOException>(() => state.Observe(Identity.Replace("laplace\"", "old\"")));
        state.Observe(Identity);
        state.Ready();
        Assert.Throws<IOException>(state.Ready);
        Assert.Throws<IOException>(() => state.Observe(Identity.Replace("123", "124")));
        Assert.Throws<IOException>(() => state.Observe("info string native initialization failed: ERROR"));
    }

    [Theory]
    [InlineData("info string providers native=legal db_probes=0")]
    [InlineData("info string providers native=trajectory+frechet db_probes=0")]
    [InlineData("info string providers depth 1 native db_probes=1")]
    [InlineData("info string providers native=syzygy from_syzygy=True")]
    public void ABestMoveAloneDoesNotQualifyAnOpening(string line)
    {
        var state = new NativeReadback("host/laplace");
        state.BeginSearch();
        state.Observe(Variation);
        state.Observe(line);
        Assert.Throws<IOException>(() => state.CheckMove("e2e4", false));
    }

    [Fact]
    public void SearchEvidenceCannotCarryOverToTheNextPosition()
    {
        var state = new NativeReadback("host/laplace");
        state.BeginSearch();
        state.Observe(Variation);
        state.Observe(Provider);
        state.CheckMove("e2e4", false);
        Assert.Throws<IOException>(() => state.CheckMove("d2d4", false));
        state.BeginSearch();
        Assert.Throws<IOException>(() => state.CheckMove("e2e4", false));
        state.Observe("info depth 0 score cp 9992 nodes 1 time 0 pv c2g2");
        state.Observe("info string providers native=syzygy from_syzygy=False syzygy_wdl=2");
        Assert.Throws<IOException>(() => state.CheckMove("c2g2", true));
        state.Observe("info string providers native=syzygy from_syzygy=True syzygy_wdl=2");
        state.CheckMove("c2g2", true);
    }
}
