using System.Text.Json;
using System.Text.Json.Serialization;
using GasForecast.Models;

namespace GasForecast.Services;

/// <summary>
/// Loads the embedded EIA weekly history (Aug 1990 - Apr 2026) once at startup.
/// Singleton: the data is static, so we only parse it one time.
/// </summary>
public class HistoricalDataService
{
    public IReadOnlyList<PricePoint> Series { get; }

    private record CompactDto(
        [property: JsonPropertyName("start")] string Start,
        [property: JsonPropertyName("days")] int[] Days,
        [property: JsonPropertyName("prices")] decimal[] Prices
    );

    public HistoricalDataService(IWebHostEnvironment env, ILogger<HistoricalDataService> log)
    {
        // ContentRootPath is the project root at runtime; Data/ is copied via .csproj
        var path = Path.Combine(env.ContentRootPath, "Data", "gas_history.json");
        if (!File.Exists(path))
        {
            log.LogError("Historical data file not found at {Path}", path);
            Series = Array.Empty<PricePoint>();
            return;
        }

        var json = File.ReadAllText(path);
        var dto = JsonSerializer.Deserialize<CompactDto>(json)
                  ?? throw new InvalidOperationException("Failed to parse gas_history.json");

        var start = DateTime.ParseExact(dto.Start, "yyyy-MM-dd", null);
        var list = new List<PricePoint>(dto.Days.Length);
        for (var i = 0; i < dto.Days.Length; i++)
        {
            list.Add(new PricePoint(start.AddDays(dto.Days[i]), dto.Prices[i]));
        }
        Series = list;
        log.LogInformation("Loaded {Count} historical weekly observations from {First:yyyy-MM-dd} to {Last:yyyy-MM-dd}",
            list.Count, list[0].Date, list[^1].Date);
    }
}
