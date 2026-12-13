using HistoryManager.Core.Interfaces;

namespace HistoryManager.Infrastructure.Turso;

public sealed class TursoCloudStorageProvider : ICloudStorageProvider
{
    public const string Id = "turso";

    private readonly ITursoPipelineClient _client;

    public string ProviderId => Id;
    public string DisplayName => "Turso (libSQL)";

    public TursoCloudStorageProvider(ITursoPipelineClient client)
    {
        _client = client;
    }

    public string NormalizeEndpoint(string rawEndpoint)
        => TursoUriValidator.NormalizeToPipelineUri(rawEndpoint).AbsoluteUri;

    public async Task TestConnectionAsync(CloudConnectionProfile profile, CancellationToken ct = default)
    {
        var uri = TursoUriValidator.NormalizeToPipelineUri(profile.EndpointUrl);
        await _client.ExecutePipelineAsync(uri, profile.AuthToken.Trim(), [new TursoStatement("SELECT 1")], ct);
    }

    public async Task InitializeSchemaAsync(CloudConnectionProfile profile, CancellationToken ct = default)
    {
        var uri = TursoUriValidator.NormalizeToPipelineUri(profile.EndpointUrl);
        await TursoSchemaMigrator.InitializeAsync(_client, uri, profile.AuthToken.Trim(), ct);
    }
}

public sealed class CloudProviderRegistry : ICloudProviderRegistry
{
    private readonly Dictionary<string, ICloudStorageProvider> _byId;

    public IReadOnlyList<ICloudStorageProvider> Providers { get; }

    public CloudProviderRegistry(IEnumerable<ICloudStorageProvider> providers)
    {
        Providers = providers.ToList();
        _byId = Providers.ToDictionary(p => p.ProviderId, StringComparer.OrdinalIgnoreCase);
    }

    public ICloudStorageProvider GetProvider(string? providerId)
    {
        if (!string.IsNullOrWhiteSpace(providerId) && _byId.TryGetValue(providerId, out var provider))
            return provider;

        return Providers.FirstOrDefault()
            ?? throw new InvalidOperationException("No cloud storage providers are registered.");
    }
}
