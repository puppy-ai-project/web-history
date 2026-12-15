using System.Text.Json;
using HistoryManager.Core.Interfaces;
using MySqlConnector;

namespace HistoryManager.Infrastructure.MySql;

/// <summary>
/// MySQL 连接参数（密码通过 ICredentialStore 单独保存，不写入明文配置）。
/// </summary>
public sealed record MySqlConnectionConfig(
    string Host,
    int Port,
    string Database,
    string Username,
    string SslMode = "Preferred");

public interface IMySqlConnectionProvider
{
    Task<string> GetConnectionStringAsync(CancellationToken ct = default);
}

public static class MySqlConnectionStringHelper
{
    public const string MysqlPasswordSecretKey = "mysql_password";

    public static MySqlConnectionConfig ParseEndpointJson(string rawEndpoint)
    {
        if (string.IsNullOrWhiteSpace(rawEndpoint))
            throw new ArgumentException("MySQL 连接配置不能为空。", nameof(rawEndpoint));

        var trimmed = rawEndpoint.Trim();
        // 支持 JSON 格式（由 UI 构造的 CloudConnectionProfile.EndpointUrl）
        if (trimmed.StartsWith('{'))
        {
            var cfg = JsonSerializer.Deserialize<MySqlConnectionConfig>(trimmed, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            }) ?? throw new ArgumentException("无效的 MySQL 连接配置。", nameof(rawEndpoint));

            return ValidateAndNormalize(cfg);
        }

        // 兼容 mysql://user@host:port/database?sslMode=Preferred 格式
        if (trimmed.StartsWith("mysql://", StringComparison.OrdinalIgnoreCase) &&
            Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            var user = Uri.UnescapeDataString(uri.UserInfo.Split(':')[0]);
            var db = uri.AbsolutePath.Trim('/');
            var port = uri.IsDefaultPort ? 3306 : uri.Port;
            var sslMode = "Preferred";
            if (!string.IsNullOrEmpty(uri.Query))
            {
                foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    var kv = pair.Split('=', 2);
                    if (kv.Length == 2 && string.Equals(kv[0], "sslMode", StringComparison.OrdinalIgnoreCase))
                        sslMode = Uri.UnescapeDataString(kv[1]);
                }
            }

            return ValidateAndNormalize(new MySqlConnectionConfig(uri.Host, port, db, user, sslMode));
        }

        throw new ArgumentException("MySQL 连接配置格式无效，请填写主机、端口、数据库名与用户名。", nameof(rawEndpoint));
    }

    public static string SerializeEndpoint(MySqlConnectionConfig config)
    {
        var normalized = ValidateAndNormalize(config);
        return JsonSerializer.Serialize(normalized);
    }

    public static string FormatSafeDisplayEndpoint(MySqlConnectionConfig config)
    {
        var normalized = ValidateAndNormalize(config);
        return $"mysql://{normalized.Username}@{normalized.Host}:{normalized.Port}/{normalized.Database} (SSL: {normalized.SslMode})";
    }

    public static MySqlConnectionConfig ValidateAndNormalize(MySqlConnectionConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (string.IsNullOrWhiteSpace(config.Host))
            throw new ArgumentException("MySQL 主机地址不能为空。");
        if (config.Port is <= 0 or > 65535)
            throw new ArgumentException("MySQL 端口必须在 1 到 65535 之间。");
        if (string.IsNullOrWhiteSpace(config.Database))
            throw new ArgumentException("MySQL 数据库名称不能为空。");
        if (string.IsNullOrWhiteSpace(config.Username))
            throw new ArgumentException("MySQL 用户名不能为空。");

        var ssl = ParseSslMode(config.SslMode).ToString();
        return new MySqlConnectionConfig(
            config.Host.Trim(),
            config.Port,
            config.Database.Trim(),
            config.Username.Trim(),
            ssl);
    }

    public static MySqlSslMode ParseSslMode(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "none" or "disabled" => MySqlSslMode.None,
        "required" => MySqlSslMode.Required,
        "verifyca" => MySqlSslMode.VerifyCA,
        "verifyfull" => MySqlSslMode.VerifyFull,
        _ => MySqlSslMode.Preferred
    };

    public static string BuildConnectionString(MySqlConnectionConfig config, string? password)
    {
        var normalized = ValidateAndNormalize(config);
        var builder = new MySqlConnectionStringBuilder
        {
            Server = normalized.Host,
            Port = (uint)normalized.Port,
            Database = normalized.Database,
            UserID = normalized.Username,
            Password = password ?? string.Empty,
            SslMode = ParseSslMode(normalized.SslMode),
            CharacterSet = "utf8mb4",
            ConnectionTimeout = 15,
            DefaultCommandTimeout = 30,
            AllowUserVariables = true,
            Pooling = true,
            MinimumPoolSize = 0,
            MaximumPoolSize = 20
        };
        return builder.ConnectionString;
    }
}

public sealed class SavedMySqlConnectionProvider : IMySqlConnectionProvider
{
    private readonly IConnectionSettingsStore _settingsStore;
    private readonly ICredentialStore _credentialStore;

    public SavedMySqlConnectionProvider(
        IConnectionSettingsStore settingsStore,
        ICredentialStore credentialStore)
    {
        _settingsStore = settingsStore;
        _credentialStore = credentialStore;
    }

    public async Task<string> GetConnectionStringAsync(CancellationToken ct = default)
    {
        var settings = await _settingsStore.LoadAsync(ct).ConfigureAwait(false);
        var config = MySqlConnectionStringHelper.ValidateAndNormalize(new MySqlConnectionConfig(
            settings.MysqlHost ?? string.Empty,
            settings.MysqlPort,
            settings.MysqlDatabase ?? string.Empty,
            settings.MysqlUsername ?? string.Empty,
            settings.MysqlSslMode));

        var password = await _credentialStore.GetSecretAsync(MySqlConnectionStringHelper.MysqlPasswordSecretKey, ct).ConfigureAwait(false);
        return MySqlConnectionStringHelper.BuildConnectionString(config, password);
    }
}
