using System.Globalization;
using System.Text.RegularExpressions;
using GasForecast.Models;
using Microsoft.Extensions.Caching.Memory;

namespace GasForecast.Services;

/// <summary>
/// Scrapes AAA's national average from gasprices.aaa.com.
///
/// AAA does NOT publish a public API. The homepage renders the current value as
/// plain text in a known format, e.g.:
///     "Today's AAA National Average $4.031 Price as of 4/23/26"
///
/// We extract this with a regex. Results are cached for the configured TTL
/// (default 60 minutes) so a page reload doesn't re-scrape.
///
/// If AAA changes their markup, the regex will fail and we'll surface a
/// graceful error to the UI rather than crash.
/// </summary>
public partial class AaaPriceFetcher : IPriceFetcher
{
    public string SourceName => "AAA";

    private const string CacheKey = "aaa_price";
    private readonly IHttpClientFactory _httpFactory;
    private readonly IMemoryCache _cache;
    private readonly ILogger<AaaPriceFetcher> _log;
    private readonly TimeSpan _cacheTtl;
    private readonly string _url;

    // Matches: "Today's AAA National Average $4.031 Price as of 4/23/26"
    // Tolerant of HTML tags between elements and curly/straight apostrophes.
    [GeneratedRegex(
        @"Today.{1,3}s\s+AAA\s+National\s+Average[^$]*\$(?<price>\d+\.\d{2,3})[^0-9]+(?<date>\d{1,2}/\d{1,2}/\d{2,4})",
        RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex AaaPattern();

    public AaaPriceFetcher(
        IHttpClientFactory httpFactory,
        IMemoryCache cache,
        IConfiguration cfg,
        ILogger<AaaPriceFetcher> log)
    {
        _httpFactory = httpFactory;
        _cache = cache;
        _log = log;
        _url = cfg["PriceSources:AaaUrl"] ?? "https://gasprices.aaa.com/";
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

            // The page is heavy; strip tags to make the regex more reliable.
            var stripped = StripHtml(html);

            var match = AaaPattern().Match(stripped);
            if (!match.Success)
            {
                _log.LogWarning("AAA regex did not match. Page may have changed structure.");
                return new CurrentPriceResult(SourceName, 0, DateTime.MinValue, false,
                    "Could not parse price from AAA page.");
            }

            var price = decimal.Parse(match.Groups["price"].Value, CultureInfo.InvariantCulture);
            var asOf = ParseAaaDate(match.Groups["date"].Value);

            var result = new CurrentPriceResult(SourceName, price, asOf, false);
            _cache.Set(CacheKey, result, _cacheTtl);
            _log.LogInformation("Fetched AAA price ${Price} as of {AsOf:d}", price, asOf);
            return result;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or FormatException)
        {
            _log.LogWarning(ex, "AAA fetch failed");
            return new CurrentPriceResult(SourceName, 0, DateTime.MinValue, false,
                $"AAA fetch failed: {ex.Message}");
        }
    }

    private static string StripHtml(string html)
    {
        // Cheap tag strip - good enough for regex extraction. Don't use this if you need real DOM.
        var noTags = Regex.Replace(html, "<[^>]+>", " ");
        // Decode the few entities we care about
        noTags = noTags.Replace("&nbsp;", " ").Replace("&amp;", "&").Replace("&#8217;", "'").Replace("&rsquo;", "'");
        // Collapse whitespace
        return Regex.Replace(noTags, @"\s+", " ");
    }

    private static DateTime ParseAaaDate(string s)
    {
        // AAA uses M/d/yy, occasionally M/d/yyyy
        var formats = new[] { "M/d/yy", "M/d/yyyy", "MM/dd/yy", "MM/dd/yyyy" };
        if (DateTime.TryParseExact(s, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            return d;
        return DateTime.UtcNow.Date;
    }
}
