namespace Eklee.HomeEnergy;

using Microsoft.AspNetCore.Http.HttpResults;

internal static class IntegrationEndpoints
{
    internal static void MapIntegrationEndpoints(this WebApplication app)
    {
        var admin = app.MapGroup("/api/admin").RequireAuthorization(HomeEnergyAuth.AdminPolicy);
        admin.MapGet("/settings", async (IHomeEnergyStore store, CancellationToken ct) =>
            TypedResults.Ok(await store.GetSettingsAsync(ct)))
            .WithSummary("Read the time zone and whether a provider secret is configured.");
        admin.MapPut("/settings", UpdateSettingsAsync)
            .AddEndpointFilter(HomeEnergyAuth.ValidateAntiforgeryAsync)
            .WithSummary("Update the time zone and optionally replace or clear the provider secret.");

        var keys = admin.MapGroup("/integration-keys");
        keys.MapGet("", async (IHomeEnergyStore store, CancellationToken ct) =>
            TypedResults.Ok(await store.ListKeysAsync(ct)))
            .WithSummary("List integration key metadata, including revoked keys.");
        keys.MapGet("/{id:guid}", async Task<Results<Ok<IntegrationKeyResponse>, NotFound>> (
            Guid id, IHomeEnergyStore store, CancellationToken ct) =>
            await store.GetKeyAsync(id, ct) is { } key ? TypedResults.Ok(key) : TypedResults.NotFound())
            .WithSummary("Read one integration key's metadata.");
        keys.MapPost("", CreateKeyAsync).AddEndpointFilter(HomeEnergyAuth.ValidateAntiforgeryAsync)
            .WithSummary("Generate a named key and disclose the full value once.");
        keys.MapDelete("/{id:guid}", async Task<Results<NoContent, NotFound>> (
            Guid id, IHomeEnergyStore store, CancellationToken ct) =>
            await store.RevokeKeyAsync(id, ct) ? TypedResults.NoContent() : TypedResults.NotFound())
            .AddEndpointFilter(HomeEnergyAuth.ValidateAntiforgeryAsync)
            .WithSummary("Revoke an integration key without deleting its metadata.");

        app.MapGet("/api/integration/status", () => TypedResults.Ok(new IntegrationStatusResponse("ok")))
            .RequireAuthorization(HomeEnergyAuth.KeyPolicy)
            .WithSummary("Verify integration access over direct HTTPS without reading energy data.");
    }

    private static async Task<Results<Ok<SettingsResponse>, ValidationProblem>> UpdateSettingsAsync(
        UpdateSettingsRequest request, IHomeEnergyStore store, CancellationToken cancellationToken)
    {
        var zone = request.TimeZone?.Trim();
        if (string.IsNullOrEmpty(zone) || zone.Length > 128 ||
            (zone != "UTC" && (!TimeZoneInfo.TryFindSystemTimeZoneById(zone, out var timeZone) || !timeZone.HasIanaId)))
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["timeZone"] = ["Enter UTC or a valid IANA time zone."] });
        }

        if (request.ProviderSecret is { Length: > 4096 })
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["providerSecret"] = ["Use at most 4096 characters."] });
        }

        return TypedResults.Ok(await store.UpdateSettingsAsync(zone, request.ProviderSecret, cancellationToken));
    }

    private static async Task<Results<Created<CreatedIntegrationKeyResponse>, ValidationProblem>> CreateKeyAsync(
        CreateIntegrationKeyRequest request, IHomeEnergyStore store, CancellationToken cancellationToken)
    {
        var name = request.Name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 100)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["name"] = ["Enter a name of 1 to 100 characters."] });
        }

        var created = await store.CreateKeyAsync(name, cancellationToken);
        return TypedResults.Created($"/api/admin/integration-keys/{created.Metadata.Id:D}", created);
    }
}

/// <summary>Names the new integration key.</summary>
internal sealed record CreateIntegrationKeyRequest(string? Name);

/// <summary>Contains only non-secret integration key metadata.</summary>
internal sealed record IntegrationKeyResponse(Guid Id, string Name, string Prefix, DateTimeOffset CreatedAt, bool Revoked);

/// <summary>Contains metadata and the full key, available only in the creation response.</summary>
internal sealed record CreatedIntegrationKeyResponse(IntegrationKeyResponse Metadata, string Key);

/// <summary>Updates the time zone; null retains the existing secret and an empty string clears it.</summary>
internal sealed record UpdateSettingsRequest(string? TimeZone, string? ProviderSecret);

/// <summary>Contains the time zone and a flag indicating whether a secret is configured.</summary>
internal sealed record SettingsResponse(string TimeZone, bool ProviderSecretConfigured);

/// <summary>Confirms that an integration presented a valid key over HTTPS.</summary>
internal sealed record IntegrationStatusResponse(string Status);
