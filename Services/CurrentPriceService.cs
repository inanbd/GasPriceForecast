using GasForecast.Models;

namespace GasForecast.Services;

/// <summary>
/// Coordinates fetching the current gas price from all configured sources.
///
/// Fetches happen in parallel. Each individual fetcher catches its own errors
/// so a slow or failing source doesn't block the page. The returned snapshot
/// includes results (and any errors) from every source.
///
/// Anchor-price selection: prefer AAA (daily, fresher) when available;
/// fall back to EIA (weekly) when not; fall back to the embedded historical
/// series when both upstreams fail. The forecast model uses the anchor price.
/// </summary>
public class CurrentPriceService
{
    private readonly IEnumerable<IPriceFetcher> _fetchers;
    private readonly HistoricalDataService _history;
    private readonly ILogger<CurrentPriceService> _log;

    public CurrentPriceService(
        IEnumerable<IPriceFetcher> fetchers,
        HistoricalDataService history,
        ILogger<CurrentPriceService> log)
    {
        _fetchers = fetchers;
        _history = history;
        _log = log;
    }

    public async Task<CurrentPriceSnapshot> GetSnapshotAsync(CancellationToken ct = default)
    {
        var snap = new CurrentPriceSnapshot();

        // Fan out concurrently
        var tasks = _fetchers.Select(async f =>
        {
            try { return await f.FetchAsync(ct); }
            catch (Exception ex)
            {
                _log.LogError(ex, "Unexpected exception in fetcher {Source}", f.SourceName);
                return new CurrentPriceResult(f.SourceName, 0, DateTime.MinValue, false, ex.Message);
            }
        }).ToArray();

        var results = await Task.WhenAll(tasks);

        foreach (var r in results)
        {
            if (string.Equals(r.Source, "AAA", StringComparison.OrdinalIgnoreCase)) snap.Aaa = r;
            else if (string.Equals(r.Source, "EIA", StringComparison.OrdinalIgnoreCase)) snap.Eia = r;
        }

        // Anchor-price selection
        if (snap.Aaa is { Error: null, Price: > 0 })
        {
            snap.AnchorPrice = snap.Aaa.Price;
            snap.AnchorSource = "AAA";
        }
        else if (snap.Eia is { Error: null, Price: > 0 })
        {
            snap.AnchorPrice = snap.Eia.Price;
            snap.AnchorSource = "EIA";
        }
        else if (_history.Series.Count > 0)
        {
            var last = _history.Series[^1];
            snap.AnchorPrice = last.Price;
            snap.AnchorSource = $"history ({last.Date:yyyy-MM-dd})";
        }

        return snap;
    }
}
