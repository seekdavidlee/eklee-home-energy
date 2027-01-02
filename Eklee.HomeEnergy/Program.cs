using Eklee.HomeEnergy;
using Microsoft.AspNetCore.DataProtection;

var builder = WebApplication.CreateBuilder(args);
var storagePath = builder.Configuration["Storage:Directory"]
    ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Eklee.HomeEnergy");
Directory.CreateDirectory(storagePath);
var browserAuth = builder.Services.AddHomeEnergyAuth(builder.Configuration);
builder.Services.AddSingleton(new HomeEnergyStore(Path.Combine(storagePath, "home-energy.db")));
builder.Services.AddSingleton<IHomeEnergyStore>(services => services.GetRequiredService<HomeEnergyStore>());
var keysPath = Path.Combine(storagePath, "protection-keys");
if (OperatingSystem.IsWindows())
    Directory.CreateDirectory(keysPath);
else
    Directory.CreateDirectory(keysPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
builder.Services.AddDataProtection().SetApplicationName("Eklee.HomeEnergy").PersistKeysToFileSystem(new DirectoryInfo(keysPath));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<IHvacReports, HvacReports>();
var reportZoneId = builder.Configuration["Thermostats:HomeTimeZone"];
builder.Services.AddSingleton(reportZoneId is null ? TimeZoneInfo.Local : TimeZoneInfo.FindSystemTimeZoneById(reportZoneId));
builder.Services.AddSingleton<ThermostatAccount>();
builder.Services.AddSingleton<Func<TccClient>>(_ => () => new(TccClient.CreateHttpClient()));
builder.Services.AddHttpClient(ThermostatCollector.WeatherClient, client =>
{
    client.BaseAddress = new Uri("https://api.open-meteo.com/");
    client.Timeout = TimeSpan.FromSeconds(5);
    client.MaxResponseContentBufferSize = 64 * 1024;
}).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
{
    AllowAutoRedirect = false,
    ActivityHeadersPropagator = null,
}).RemoveAllLoggers();
builder.Services.AddHttpClient<IWeatherZipLookup, WeatherZipLookup>(client =>
{
    client.BaseAddress = new Uri("https://geocoding-api.open-meteo.com/");
    client.Timeout = TimeSpan.FromSeconds(5);
    client.MaxResponseContentBufferSize = 512 * 1024;
}).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
{
    AllowAutoRedirect = false,
    ActivityHeadersPropagator = null,
}).RemoveAllLoggers();
builder.Services.AddSingleton<ThermostatCollector>();
builder.Services.AddHostedService(services => services.GetRequiredService<ThermostatCollector>());
builder.Services.AddOpenApi();
builder.Services.AddProblemDetails();

var app = builder.Build();
await app.Services.GetRequiredService<IHomeEnergyStore>().InitializeAsync(app.Lifetime.ApplicationStopping);

app.UseExceptionHandler();
app.UseStatusCodePages();
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/api") && context.Request.Path != "/api/health")
    {
        context.Response.Headers.CacheControl = "no-store";
    }

    await next(context);
});

app.UseDefaultFiles();
app.UseStaticFiles();
app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/api/health", () => Results.Ok(new { status = "ok" }));
app.MapHomeEnergyAuth(browserAuth);
app.MapIntegrationEndpoints();
app.MapEnergyFeedEndpoints();
app.MapThermostatEndpoints();
app.MapFallbackToFile("/hvac-runtime-reports", "index.html");
app.MapFallbackToFile("/settings", "index.html");
app.MapFallbackToFile("/settings/integrations", "index.html");
app.MapFallbackToFile("/settings/thermostats", "index.html");
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.Run();

/// <summary>Entry point for the Home Energy web host.</summary>
public partial class Program;
