using GasForecast.Models;
using System.Globalization;

namespace GasForecast.Services;

/// <summary>
/// Forecasts U.S. retail gasoline prices using a transparent blend of three signals:
///
///   1. Recent momentum  - linear fit on the log of the last N weeks of history,
///                         with the slope CAPPED at +/-1.5% per week to prevent
///                         short-term shocks from being naively extrapolated.
///   2. Seasonality      - average week-of-year deviation from a centered 52-week
///                         rolling mean, computed across all available history.
///   3. Mean reversion   - exponential pull toward the trailing 12-month average
///                         price (half-life ~13 weeks), so the long-horizon
///                         forecast settles toward a sensible anchor.
///
/// 80% prediction intervals are derived from the realized weekly log-volatility
/// of the past year, scaled by sqrt(horizon).
///
/// The model can take a "current price" anchor that overrides the last historical
/// value - so when AAA reports a fresher daily price, that's what the forecast
/// builds from.
///
/// Backtest harness: walk-forward evaluation. At each test point we build the
/// model using ONLY data available at that point and compare the H-week-ahead
/// forecast to the actual price.
/// </summary>
public class ForecastService
{
    private readonly HistoricalDataService _history;

    // Pre-computed once: seasonal index by ISO week of year.
    private readonly Dictionary<int, double> _seasonalIndex;

    // Pre-computed once: realized log-volatility over last 52 weeks.
    private readonly double _recentLogVol;

    public ForecastService(HistoricalDataService history)
    {
        _history = history;
        _seasonalIndex = BuildSeasonalIndex(history.Series);
        _recentLogVol = ComputeRecentLogVol(history.Series, weeks: 52);
    }

    /// <summary>
    /// Generate a forecast. If <paramref name="currentPrice"/> is non-null it
    /// replaces the last historical price as the forecast's starting anchor.
    /// </summary>
    public List<ForecastPoint> Forecast(
        ForecastParameters p,
        decimal? currentPrice = null,
        DateTime? currentDate = null)
    {
        var series = _history.Series;
        if (series.Count == 0) return new List<ForecastPoint>();

        var lastIdx = series.Count - 1;
        var lastDate = currentDate ?? series[lastIdx].Date;
        var lastPrice = (double)(currentPrice ?? series[lastIdx].Price);

        // Build the trend slice. If a fresher current price was supplied, append
        // it logically to the end of the trend window so the slope reflects it.
        var trendWindow = Math.Clamp(p.TrendWindow, 4, 52);
        var startIdx = Math.Max(0, lastIdx - trendWindow + 1);
        var slice = new List<double>(trendWindow);
        for (var i = startIdx; i <= lastIdx; i++) slice.Add(Math.Log((double)series[i].Price));

        // Replace the last element with the supplied current price (if any) so
        // the trend fit reflects the freshest data point.
        if (currentPrice is { } cp && cp > 0)
        {
            slice[^1] = Math.Log((double)cp);
        }

        var (m, _) = LinearFit(slice);
        var cappedSlope = Math.Clamp(m, -0.015, 0.015);

        // 1-year average anchor (in real prices, then logged)
        var yearWindow = Math.Min(52, series.Count);
        double yearSum = 0;
        for (var i = series.Count - yearWindow; i < series.Count; i++)
            yearSum += (double)series[i].Price;
        var yearAvg = yearSum / yearWindow;
        var logAnchor = Math.Log(yearAvg);

        var lastLogPrice = Math.Log(lastPrice);

        var horizon = Math.Clamp(p.HorizonWeeks, 1, 104);
        var output = new List<ForecastPoint>(horizon);

        for (var h = 1; h <= horizon; h++)
        {
            // Trend extrapolation, anchored at the latest log price.
            var trendLog = lastLogPrice + cappedSlope * h;

            // Mean-reversion blend: exponential pull toward the year average.
            // weight = 0.6 * (1 - exp(-h / 13))  --> ~0.36 at h=13, ~0.52 at h=26.
            var pullStrength = (1.0 - Math.Exp(-h / 13.0)) * 0.6;
            var blendedLog = trendLog * (1 - pullStrength) + logAnchor * pullStrength;

            var futureDate = lastDate.AddDays(h * 7);
            var w = IsoWeekOfYear(futureDate);
            var seasonalMult = 1.0 + (LookupSeasonal(w) - 1.0) * 0.4;

            var shockMult = 1.0 + (p.OilShockPct / 100.0) * Math.Min(1.0, h / 8.0);
            var sentMult = 1.0 + p.SentimentBias * 0.04;

            var point = Math.Exp(blendedLog) * seasonalMult * shockMult * sentMult;

            var sigma = _recentLogVol * Math.Sqrt(h);
            var lower = point * Math.Exp(-1.28 * sigma);  // 80% CI (z=1.28)
            var upper = point * Math.Exp( 1.28 * sigma);

            output.Add(new ForecastPoint(
                futureDate,
                Math.Round((decimal)point, 3),
                Math.Round((decimal)lower, 3),
                Math.Round((decimal)upper, 3)
            ));
        }

        return output;
    }

    /// <summary>
    /// Walk-forward backtest. At each test point in the recent past we generate
    /// a forecast using only data available at that point, then compare the
    /// h-week-ahead forecast to the actual observed value.
    /// </summary>
    public BacktestResult Backtest(int horizon = 12, int samples = 60)
    {
        var series = _history.Series;
        const int minHistory = 200;
        var usable = series.Count - horizon - 1;
        var startIdx = Math.Max(minHistory, usable - samples);

        var errors = new List<double>();
        for (var i = startIdx; i < usable; i++)
        {
            // Forecast 'horizon' weeks ahead using only series[0..i].
            var subSeries = series.Take(i + 1).ToList();
            var subAnchor = subSeries[^1].Price;
            var subPredicted = ForecastSubseries(subSeries, horizon).LastOrDefault();
            if (subPredicted is null) continue;

            var actual = (double)series[i + horizon].Price;
            var predicted = (double)subPredicted.Price;
            errors.Add(Math.Abs(predicted - actual) / actual);
        }

        if (errors.Count == 0) return new BacktestResult(0, 0, 0);
        errors.Sort();
        var median = errors[errors.Count / 2];
        var mean = errors.Average();
        return new BacktestResult(median, mean, errors.Count);
    }

    /// <summary>Forecast against an arbitrary subseries (used by backtest).</summary>
    private List<ForecastPoint> ForecastSubseries(IReadOnlyList<PricePoint> series, int horizon)
    {
        if (series.Count == 0) return new();
        var trendWindow = 12;
        var startIdx = Math.Max(0, series.Count - trendWindow);
        var logs = new List<double>();
        for (var i = startIdx; i < series.Count; i++) logs.Add(Math.Log((double)series[i].Price));
        var (m, _) = LinearFit(logs);
        var capped = Math.Clamp(m, -0.015, 0.015);

        var yearWindow = Math.Min(52, series.Count);
        var yearAvg = series.Skip(series.Count - yearWindow).Sum(x => (double)x.Price) / yearWindow;
        var logAnchor = Math.Log(yearAvg);
        var lastLog = Math.Log((double)series[^1].Price);
        var lastDate = series[^1].Date;

        var output = new List<ForecastPoint>(horizon);
        for (var h = 1; h <= horizon; h++)
        {
            var trendLog = lastLog + capped * h;
            var pull = (1.0 - Math.Exp(-h / 13.0)) * 0.6;
            var blended = trendLog * (1 - pull) + logAnchor * pull;
            var w = IsoWeekOfYear(lastDate.AddDays(h * 7));
            var seasonal = 1.0 + (LookupSeasonal(w) - 1.0) * 0.4;
            var point = Math.Exp(blended) * seasonal;
            output.Add(new ForecastPoint(lastDate.AddDays(h * 7),
                (decimal)point, (decimal)point, (decimal)point));
        }
        return output;
    }

    // ---- helpers ----

    private double LookupSeasonal(int week) =>
        _seasonalIndex.TryGetValue(week, out var v) ? v : 1.0;

    private static (double Slope, double Intercept) LinearFit(List<double> ys)
    {
        var n = ys.Count;
        double sx = 0, sy = 0, sxx = 0, sxy = 0;
        for (var i = 0; i < n; i++)
        {
            sx += i; sy += ys[i];
            sxx += i * i; sxy += i * ys[i];
        }
        var denom = n * sxx - sx * sx;
        if (denom == 0) return (0, sy / n);
        var slope = (n * sxy - sx * sy) / denom;
        var intercept = (sy - slope * sx) / n;
        return (slope, intercept);
    }

    private static Dictionary<int, double> BuildSeasonalIndex(IReadOnlyList<PricePoint> series)
    {
        var idx = new Dictionary<int, double>();
        if (series.Count < 60) return idx;

        const int W = 52;
        var half = W / 2;
        var ratios = new double?[series.Count];
        for (var i = half; i < series.Count - half; i++)
        {
            double sum = 0;
            for (var j = i - half; j < i - half + W; j++) sum += (double)series[j].Price;
            var mean = sum / W;
            if (mean > 0) ratios[i] = (double)series[i].Price / mean;
        }

        var buckets = new Dictionary<int, List<double>>();
        for (var i = 0; i < series.Count; i++)
        {
            if (ratios[i] is not double r) continue;
            var w = IsoWeekOfYear(series[i].Date);
            if (!buckets.TryGetValue(w, out var list))
                buckets[w] = list = new List<double>();
            list.Add(r);
        }

        for (var w = 1; w <= 53; w++)
            idx[w] = buckets.TryGetValue(w, out var list) && list.Count > 0
                ? list.Average()
                : 1.0;

        return idx;
    }

    private static double ComputeRecentLogVol(IReadOnlyList<PricePoint> series, int weeks)
    {
        if (series.Count < weeks + 1) return 0.02;  // fallback
        var slice = series.Skip(series.Count - weeks - 1).ToList();
        var rets = new List<double>();
        for (var i = 1; i < slice.Count; i++)
            rets.Add(Math.Log((double)slice[i].Price / (double)slice[i - 1].Price));
        var mean = rets.Average();
        var v = rets.Average(r => (r - mean) * (r - mean));
        return Math.Sqrt(v);
    }

    private static int IsoWeekOfYear(DateTime date) =>
        ISOWeek.GetWeekOfYear(date);
}
