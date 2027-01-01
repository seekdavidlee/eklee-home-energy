using Eklee.HomeEnergy;
using Microsoft.AspNetCore.DataProtection;

var builder = WebApplication.CreateBuilder(args);
var storagePath = builder.Configuration["Storage:Directory"]
    ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Eklee.HomeEnergy");
Directory.CreateDirectory(storagePath);
using var certificate = HomeEnergyAuth.LoadProtectionCertificate(builder.Configuration);
var protection = builder.Services.AddDataProtection().SetApplicationName("Eklee.HomeEnergy");
if (certificate is null)
{
    protection.UseEphemeralDataProtectionProvider();
}
else
{
    protection.PersistKeysToFileSystem(Directory.CreateDirectory(Path.Combine(storagePath, "keys")))
        .ProtectKeysWithCertificate(certificate).UnprotectKeysWithAnyCertificate(certificate);
}

var browserAuth = builder.Services.AddHomeEnergyAuth(builder.Configuration, certificate is not null);
builder.Services.AddSingleton<IHomeEnergyStore>(services => new HomeEnergyStore(
    Path.Combine(storagePath, "home-energy.db"), services.GetRequiredService<IDataProtectionProvider>()));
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
