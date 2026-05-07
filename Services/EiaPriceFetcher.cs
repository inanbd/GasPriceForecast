using System.Globalization;
using System.Text.RegularExpressions;
using GasForecast.Models;
using Microsoft.Extensions.Caching.Memory;

namespace GasForecast.Services;

/// <summary>
/// Fetches the latest weekly U.S. retail regular-gasoline price from the EIA's
/// Weekly Retail Gasoline & Diesel Update page.
///
/// The EIA publishes Mondays. The page renders an HTML table with rows of the
/// form: "<td>MM/DD</td><td>1.234</td>" where the row label gives the year-month.
/// Parsing strategy: walk the rendered text for "MM/DD" + price patterns and
/// pick the most recent.
///
/// Cached for 1 hour (it only updates once a week anyway).
/// </summary>
public partial class EiaPriceFetcher : IPriceFetcher
{
    public string SourceName => "EIA";

    private const string CacheKey = "eia_price";
    private readonly IHttpClientFactory _httpFactory;
    private readonly IMemoryCache _cache;
    private readonly ILogger<EiaPriceFetcher> _log;
    private readonly TimeSpan _cacheTtl;
    private readonly string _url;

    // Matches a year header like "2026-Apr" so we can keep track of the active year/month
    // while scanning subsequent date/price pairs.
    [GeneratedRegex(@"\b(?<year>\d{4})-(?<mon>Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Oct|Nov|Dec)\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex MonthHeaderPattern();

    // Matches "MM/DD <something> 1.234" - the price has 3 decimals on the EIA page.
    [GeneratedRegex(@"(?<m>\d{1,2})/(?<d>\d{1,2})\s*[^0-9.]{0,8}(?<price>\d+\.\d{3})\b")]
    private static partial Regex DatePricePattern();

    public EiaPriceFetcher(
        IHttpClientFactory httpFactory,
        IMemoryCache cache,
        IConfiguration cfg,
        ILogger<EiaPriceFetcher> log)
    {
        _httpFactory = httpFactory;
        _cache = cache;
        _log = log;
        _url = cfg["PriceSources:EiaUrl"]
               ?? "https://www.eia.gov/dnav/pet/hist/LeafHandler.ashx?n=PET&s=EMM_EPMR_PTE_NUS_DPG&f=W";
        var minutes = cfg.GetValue<int?>("PriceSources:CacheMinutes") ?? 60;
        _cacheTtl = TimeSpan.FromMinutes(minutes);
    }

    public async Task<CurrentPriceResult> FetchAsync(CancellationToken ct = default)
    {
        if (_cache.TryGetValue<CurrentPriceResult>(CacheKey, out var cached) && cached is not null)
        {
            return cached with { FromCache = true };
        }

        try
        {
            var http = _httpFactory.CreateClient("PriceClient");
            using var resp = await http.GetAsync(_url, ct);
            resp.EnsureSuccessStatusCode();
            var html = await resp.Content.ReadAsStringAsync(ct);

            var (price, date) = ExtractLatest(html);
            if (price <= 0)
            {
                return new CurrentPriceResult(SourceName, 0, DateTime.MinValue, false,
                    "Could not parse latest price from EIA page.");
            }

            var result = new CurrentPriceResult(SourceName, price, date, false);
            _cache.Set(CacheKey, result, _cacheTtl);
            _log.LogInformation("Fetched EIA price ${Price} for week ending {AsOf:d}", price, date);
            return result;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or FormatException)
        {
            _log.LogWarning(ex, "EIA fetch failed");
            return new CurrentPriceResult(SourceName, 0, DateTime.MinValue, false,
                $"EIA fetch failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Walks the page top-to-bottom, tracking the most recent "YYYY-Mon" header,
    /// and pairs any subsequent "MM/DD ... 1.234" tokens to that year. The latest
    /// pair wins.
    /// </summary>
    internal static (decimal Price, DateTime Date) ExtractLatest(string html)
    {
        // Strip tags, normalize whitespace
        var text = Regex.Replace(html, "<[^>]+>", " ");
        text = Regex.Replace(text, @"\s+", " ");

        var monthMatches = MonthHeaderPattern().Matches(text);
        var pairMatches = DatePricePattern().Matches(text);

        DateTime latestDate = DateTime.MinValue;
        decimal latestPrice = 0m;

        foreach (Match pair in pairMatches)
        {
            if (!int.TryParse(pair.Groups["m"].Value, out var mm) ||
                !int.TryParse(pair.Groups["d"].Value, out var dd))
                continue;
            if (mm < 1 || mm > 12 || dd < 1 || dd > 31) continue;

            // Find the year header that came before this pair in the document.
            int year = 0;
            foreach (Match h in monthMatches)
            {
                if (h.Index < pair.Index)
                    year = int.Parse(h.Groups["year"].Value, CultureInfo.InvariantCulture);
                else
                    break;
            }
            if (year == 0) continue;

            DateTime d;
            try { d = new DateTime(year, mm, dd); }
            catch { continue; }

            if (d > latestDate)
            {
                if (decimal.TryParse(pair.Groups["price"].Value, NumberStyles.Float,
                                     CultureInfo.InvariantCulture, out var price))
                {
                    // Sanity check: U.S. retail gas has been between roughly $0.80 and $6.00
                    if (price > 0.5m && price < 10m)
                    {
                        latestDate = d;
                        latestPrice = price;
                    }
                }
            }
        }

        return (latestPrice, latestDate);
    }
}
