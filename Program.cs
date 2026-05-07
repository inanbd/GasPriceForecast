using GasForecast.Services;

var builder = WebApplication.CreateBuilder(args);

// MVC + Razor
builder.Services.AddControllersWithViews();

// In-memory caching for upstream price fetches (so we don't hammer EIA/AAA)
builder.Services.AddMemoryCache();

// HttpClient with a sensible UA header for the price scrapers
builder.Services.AddHttpClient("PriceClient", client =>
{
    client.Timeout = TimeSpan.FromSeconds(15);
    client.DefaultRequestHeaders.Add(
        "User-Agent",
        "Mozilla/5.0 (compatible; GasForecastApp/1.0; +https://example.com/contact)"
    );
    client.DefaultRequestHeaders.Add("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
});

// Domain services
builder.Services.AddSingleton<HistoricalDataService>();
builder.Services.AddSingleton<IPriceFetcher, AaaPriceFetcher>();
builder.Services.AddSingleton<IPriceFetcher, EiaPriceFetcher>();
builder.Services.AddSingleton<CurrentPriceService>();
builder.Services.AddSingleton<ForecastService>();

var app = builder.Build();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
    app.UseHsts();
}

app.UseHttpsRedirection();
app.UseStaticFiles();
app.UseRouting();

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}");

app.Run();
