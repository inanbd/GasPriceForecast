using GasForecast.Models;
using GasForecast.Services;
using Microsoft.AspNetCore.Mvc;

namespace GasForecast.Controllers;

public class HomeController : Controller
{
    private readonly CurrentPriceService _prices;
    private readonly ForecastService _forecast;
    private readonly HistoricalDataService _history;

    public HomeController(
        CurrentPriceService prices,
        ForecastService forecast,
        HistoricalDataService history)
    {
        _prices = prices;
        _forecast = forecast;
        _history = history;
    }

    /// <summary>
    /// Default view: fetches current price, runs forecast with default parameters,
    /// renders the dashboard.
    /// </summary>
    public async Task<IActionResult> Index(
        int? horizon, int? trend, double? shock, double? sentiment,
        CancellationToken ct)
    {
        var parameters = new ForecastParameters
        {
            HorizonWeeks = Math.Clamp(horizon ?? 26, 4, 78),
            TrendWindow = Math.Clamp(trend ?? 12, 4, 52),
            OilShockPct = Math.Clamp(shock ?? 0, -30, 30),
            SentimentBias = Math.Clamp(sentiment ?? 0, -1, 1),
        };

        // Step 1: pull the current price (parallel fan-out to AAA + EIA, with cache)
        var snap = await _prices.GetSnapshotAsync(ct);

        // Step 2: forecast using the freshest available anchor
        var anchorDate = snap.Aaa is { Error: null, Price: > 0 } ? snap.Aaa.AsOf
                       : snap.Eia is { Error: null, Price: > 0 } ? snap.Eia.AsOf
                       : (DateTime?)null;
        var forecast = _forecast.Forecast(parameters,
            currentPrice: snap.AnchorPrice > 0 ? snap.AnchorPrice : null,
            currentDate: anchorDate);

        // Step 3: backtest stats (cheap; runs in-memory on history)
        var backtest = _forecast.Backtest(horizon: 12, samples: 60);

        // Step 4: prepare recent history slice for the chart (last 5 years)
        var cutoff = _history.Series[^1].Date.AddYears(-5);
        var recent = _history.Series.Where(p => p.Date >= cutoff).ToList();

        // Step 5: stats
        var latest = _history.Series[^1];
        var oneYearAgo = _history.Series
            .OrderBy(p => Math.Abs((p.Date - latest.Date.AddYears(-1)).TotalDays))
            .First();
        var yoy = (latest.Price - oneYearAgo.Price) / oneYearAgo.Price * 100m;
        var oneYrAvg = _history.Series
            .Skip(Math.Max(0, _history.Series.Count - 52))
            .Average(p => p.Price);

        var vm = new ForecastViewModel
        {
            CurrentPrice = snap,
            RecentHistory = recent,
            Forecast = forecast,
            Backtest = backtest,
            Parameters = parameters,
            LatestHistoricalDate = latest.Date,
            LatestHistoricalPrice = latest.Price,
            OneYearAverage = Math.Round(oneYrAvg, 3),
            YearOverYearPct = Math.Round(yoy, 2),
        };

        return View(vm);
    }

    /// <summary>JSON endpoint for AJAX refresh of the current price block.</summary>
    [HttpGet]
    public async Task<IActionResult> CurrentPrice(CancellationToken ct)
    {
        var snap = await _prices.GetSnapshotAsync(ct);
        return Json(snap);
    }

    /// <summary>JSON endpoint for re-running the forecast with new parameters
    /// without a full page reload. The chart can call this to update.</summary>
    [HttpGet]
    public async Task<IActionResult> ForecastJson(
        int horizon = 26, int trend = 12, double shock = 0, double sentiment = 0,
        CancellationToken ct = default)
    {
        var p = new ForecastParameters
        {
            HorizonWeeks = Math.Clamp(horizon, 4, 78),
            TrendWindow = Math.Clamp(trend, 4, 52),
            OilShockPct = Math.Clamp(shock, -30, 30),
            SentimentBias = Math.Clamp(sentiment, -1, 1),
        };

        var snap = await _prices.GetSnapshotAsync(ct);
        var anchorDate = snap.Aaa is { Error: null, Price: > 0 } ? snap.Aaa.AsOf
                       : snap.Eia is { Error: null, Price: > 0 } ? snap.Eia.AsOf
                       : (DateTime?)null;
        var forecast = _forecast.Forecast(p,
            currentPrice: snap.AnchorPrice > 0 ? snap.AnchorPrice : null,
            currentDate: anchorDate);

        return Json(new
        {
            anchorPrice = snap.AnchorPrice,
            anchorSource = snap.AnchorSource,
            anchorDate,
            forecast = forecast.Select(f => new
            {
                date = f.Date.ToString("yyyy-MM-dd"),
                price = f.Price,
                lower = f.Lower,
                upper = f.Upper
            })
        });
    }

    public IActionResult Error() => View();
}
