namespace HistoryManager.Core.Interfaces;

/// <summary>
/// Provider-agnostic connection profile for any cloud storage backend (e.g., Turso, D1, Postgres, etc.).
/// </summary>
public sealed record CloudConnectionProfile(
    string ProviderId,
    string EndpointUrl,
    string AuthToken);

/// <summary>
/// Strategy interface for a cloud history storage backend.
/// Future cloud platforms (e.g. Supabase, Cloudflare D1, self-hosted SQLite/Postgres)
/// only need to implement this interface and register with ICloudProviderRegistry.
/// </summary>
public interface ICloudStorageProvider
{
    string ProviderId { get; }
    string DisplayName { get; }
    string NormalizeEndpoint(string rawEndpoint);
    Task TestConnectionAsync(CloudConnectionProfile profile, CancellationToken ct = default);
    Task InitializeSchemaAsync(CloudConnectionProfile profile, CancellationToken ct = default);
}

/// <summary>
/// Registry / factory resolving the active ICloudStorageProvider by ProviderId.
/// </summary>
public interface ICloudProviderRegistry
{
    IReadOnlyList<ICloudStorageProvider> Providers { get; }
    ICloudStorageProvider GetProvider(string? providerId);
}
