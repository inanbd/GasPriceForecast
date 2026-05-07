# GasForecast

ASP.NET Core 8 MVC app that forecasts U.S. retail gasoline prices.
Anchors the forecast on **live current price data** scraped from AAA (daily)
and the EIA (weekly), with a transparent statistical model trained on 36
years of EIA history.

## Run it

```bash
dotnet restore
dotnet run
```

Then open the URL it logs (e.g. `http://localhost:5099`).

> Requires .NET 8 SDK. No NuGet packages outside the framework — `dotnet restore`
> only resolves the implicit ASP.NET Core reference.

## What it does

On every page load, the app:

1. **Fetches the current national average gas price in parallel from two sources:**
   - **AAA** (`gasprices.aaa.com`) — daily, scraped from the homepage's display value
   - **EIA** (`eia.gov`) — weekly, parsed from the official Weekly Retail Gasoline & Diesel page
2. **Picks the freshest available value** as the forecast anchor (AAA → EIA → embedded history fallback).
3. **Runs a forecast** using a trend + seasonality + mean-reversion blend, trained on 1,856 weekly observations from 1990–2026.
4. **Renders a dashboard** showing the live price (with both sources visible), the forecast curve with an 80% confidence band, controls to tweak the model, and a backtest accuracy panel.

Both fetchers cache for 60 minutes and degrade gracefully — if AAA is down, the page still renders with EIA's value, and vice versa. If both upstreams fail, the page falls back to the latest embedded historical reading.

## Architecture

```
Controllers/
  HomeController.cs          ─── /  /Home/CurrentPrice  /Home/ForecastJson

Services/
  HistoricalDataService.cs   ─── loads Data/gas_history.json once at startup
  IPriceFetcher.cs           ─── strategy interface
  AaaPriceFetcher.cs         ─── scrapes AAA homepage with regex
  EiaPriceFetcher.cs         ─── parses EIA weekly table
  CurrentPriceService.cs     ─── parallel fan-out + anchor selection
  ForecastService.cs         ─── trend + season + reversion model + backtest

Models/Models.cs             ─── records and view models
Views/                       ─── Razor views
wwwroot/css/site.css         ─── editorial-style theme
Data/gas_history.json        ─── 1,856 weekly observations 1990-08 to 2026-04
```

## Forecast model

Three signals blended together:

- **Recent momentum** — linear fit on the log of the last N weeks, with the slope **clamped to ±1.5%/week**. Without the cap, a single short-term shock would naively extrapolate into nonsense (try setting the cap to ±10% and you'll see why it's there).
- **Seasonality** — average week-of-year deviation from a centered 52-week rolling mean, computed across all 36 years of history.
- **Mean reversion** — exponential pull toward the trailing 12-month average price, half-life ≈ 13 weeks.

80% prediction intervals come from the realized log-volatility of the past year, scaled by √horizon.

**Backtest performance** (walk-forward, evaluated on the last 60 weeks):
- 4-week horizon: ~2.8% median error
- 12-week horizon: ~3.8% median error

## What this isn't

This uses three signals (AAA daily, EIA weekly, EIA history) and a transparent statistical model. It does **not** ingest crude oil futures, refinery utilization, FX, geopolitical news, hurricane forecasts, or any of the other inputs that real institutional forecasters use. Treat it as an exploration tool, not a procurement instrument.

## Notes on scrapers

Both scrapers depend on the upstream site's HTML structure. If AAA or the EIA changes their page markup, the regex extraction will fail — but the failure is contained: the affected source card will display an error message, and the anchor falls through to the next source. To debug, check the application logs (the fetchers log warnings on parse failures).
