namespace GasForecast.Models;

/// <summary>
/// A single observation of the national average regular gasoline price.
/// </summary>
public record PricePoint(DateTime Date, decimal Price);

/// <summary>
/// A forecasted price with an 80% prediction interval.
/// </summary>
public record ForecastPoint(DateTime Date, decimal Price, decimal Lower, decimal Upper);

/// <summary>
/// Result of a current-price fetch. Source identifies which upstream
/// produced the value (AAA, EIA) and AsOf is the publish date upstream
/// reported (not the time we fetched).
/// </summary>
public record CurrentPriceResult(
    string Source,
    decimal Price,
    DateTime AsOf,
    bool FromCache,
    string? Error = null
);

/// <summary>
/// Aggregated current-price view: includes both AAA (daily) and EIA (weekly)
/// readings if available, and notes any failures so the UI can show them.
/// </summary>
public class CurrentPriceSnapshot
{
    public CurrentPriceResult? Aaa { get; set; }
    public CurrentPriceResult? Eia { get; set; }

    /// <summary>Best-available price for use as the forecast anchor.</summary>
    public decimal AnchorPrice { get; set; }

    /// <summary>Which source supplied the AnchorPrice.</summary>
    public string AnchorSource { get; set; } = "history";
}

/// <summary>
/// Backtest summary statistics over a walk-forward evaluation.
/// </summary>
public record BacktestResult(double MedianAbsolutePctError, double MeanAbsolutePctError, int Samples);

/// <summary>
/// View model passed to the Razor view.
/// </summary>
public class ForecastViewModel
{
    public CurrentPriceSnapshot CurrentPrice { get; set; } = new();
    public List<PricePoint> RecentHistory { get; set; } = new();
    public List<ForecastPoint> Forecast { get; set; } = new();
    public BacktestResult Backtest { get; set; } = new(0, 0, 0);
    public ForecastParameters Parameters { get; set; } = new();
    public DateTime LatestHistoricalDate { get; set; }
    public decimal LatestHistoricalPrice { get; set; }
    public decimal OneYearAverage { get; set; }
    public decimal YearOverYearPct { get; set; }
}

public class ForecastParameters
{
    public int HorizonWeeks { get; set; } = 26;
    public int TrendWindow { get; set; } = 12;
    public double OilShockPct { get; set; } = 0;
    public double SentimentBias { get; set; } = 0;
}
