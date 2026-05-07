using GasForecast.Models;

namespace GasForecast.Services;

/// <summary>
/// Strategy for fetching the current national average gas price from a single upstream.
/// Implementations should be resilient: they catch their own exceptions and return
/// a result with Error set rather than throwing, so one bad source doesn't kill the page.
/// </summary>
public interface IPriceFetcher
{
    /// <summary>Short name of the source, e.g. "AAA" or "EIA".</summary>
    string SourceName { get; }

    Task<CurrentPriceResult> FetchAsync(CancellationToken ct = default);
}
