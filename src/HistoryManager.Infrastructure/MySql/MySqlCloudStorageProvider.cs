using HistoryManager.Core.Interfaces;
using MySqlConnector;

namespace HistoryManager.Infrastructure.MySql;

public sealed class MySqlCloudStorageProvider : ICloudStorageProvider
{
    public const string Id = "mysql";

    public string ProviderId => Id;
    public string DisplayName => "MySQL";

    public string NormalizeEndpoint(string rawEndpoint)
    {
        var config = MySqlConnectionStringHelper.ParseEndpointJson(rawEndpoint);
        return MySqlConnectionStringHelper.FormatSafeDisplayEndpoint(config);
    }

    public async Task TestConnectionAsync(CloudConnectionProfile profile, CancellationToken ct = default)
    {
        var config = MySqlConnectionStringHelper.ParseEndpointJson(profile.EndpointUrl);
        var cs = MySqlConnectionStringHelper.BuildConnectionString(config, profile.AuthToken);
        await using var conn = new MySqlConnection(cs);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new MySqlCommand("SELECT 1", conn);
        await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
    }

    public async Task InitializeSchemaAsync(CloudConnectionProfile profile, CancellationToken ct = default)
    {
        var config = MySqlConnectionStringHelper.ParseEndpointJson(profile.EndpointUrl);
        var cs = MySqlConnectionStringHelper.BuildConnectionString(config, profile.AuthToken);
        await MySqlSchemaMigrator.InitializeAsync(cs, ct).ConfigureAwait(false);
    }
}
