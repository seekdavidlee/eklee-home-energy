using Eklee.HomeEnergy;

var builder = WebApplication.CreateBuilder(args);
var storagePath = builder.Configuration["Storage:Directory"]
    ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Eklee.HomeEnergy");
Directory.CreateDirectory(storagePath);
var browserAuth = builder.Services.AddHomeEnergyAuth(builder.Configuration);
builder.Services.AddSingleton<IHomeEnergyStore>(new HomeEnergyStore(Path.Combine(storagePath, "home-energy.db")));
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
app.MapFallbackToFile("/settings", "index.html");
app.MapFallbackToFile("/settings/integrations", "index.html");
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.Run();

/// <summary>Entry point for the Home Energy web host.</summary>
public partial class Program;
