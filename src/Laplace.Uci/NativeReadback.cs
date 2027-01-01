using System.Text.Json;

namespace Laplace.Uci;

/// <summary>Correlate readiness and the scored native search within one verification session.</summary>
public sealed class NativeReadback(string knowledge)
{
    private const string Identity = "info string laplace database ";
    private const string Provider = "info string providers native=";
    private string? cluster, database, pv, source;
    private bool fresh, tablebase, probed;

    public void Observe(string line)
    {
        if (line.StartsWith("info string native initialization failed", StringComparison.Ordinal))
            throw new IOException("Native UCI initialization failed before readiness.");
        if (line.StartsWith(Identity, StringComparison.Ordinal))
        {
            using var data = JsonDocument.Parse(line[Identity.Length..]);
            var opened = data.RootElement.GetProperty("Database").GetString();
            var server = data.RootElement.GetProperty("Cluster").GetString();
            if (string.IsNullOrWhiteSpace(opened) || string.IsNullOrWhiteSpace(server) ||
                (knowledge.Contains('/') && !knowledge.EndsWith("/" + opened, StringComparison.Ordinal)) ||
                (cluster != null && (server != cluster || opened != database)))
                throw new IOException("UCI database identity changed or disagrees with the configured substrate.");
            (cluster, database, fresh) = (server, opened, true);
        }
        else if (line.StartsWith(Provider, StringComparison.Ordinal))
        {
            var fields = line[Provider.Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            source = fields.FirstOrDefault();
            tablebase = fields.Contains("from_syzygy=True") && source == "syzygy" && fields.Contains("syzygy_wdl=2");
            probed = fields.Any(f => f.StartsWith("db_probes=", StringComparison.Ordinal) &&
                                    int.TryParse(f["db_probes=".Length..], out var probes) && probes > 0);
        }
        else if (line.StartsWith("info depth ", StringComparison.Ordinal))
        {
            var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            int index = Array.IndexOf(fields, "pv");
            if (index > 5 && index + 1 < fields.Length && fields[3] == "score" &&
                fields[4] is "cp" or "mate" && int.TryParse(fields[5], out _))
                pv = fields[index + 1];
        }
    }

    public void Ready()
    {
        if (!fresh) throw new IOException("No current native UCI database identity before readyok.");
        fresh = false;
    }

    public void BeginSearch()
    {
        pv = source = null;
        tablebase = probed = false;
    }

    public void CheckMove(string move, bool requireTablebase)
    {
        if (pv != move || string.IsNullOrWhiteSpace(source))
            throw new IOException("Native provider or scored principal variation missing or inconsistent with bestmove.");
        if (!requireTablebase && (source != "trajectory+frechet" || !probed))
            throw new IOException("The initial position did not use rated native trajectories.");
        if (requireTablebase && !tablebase)
            throw new IOException("The declared Syzygy tables did not supply the endgame move.");
    }
}
