using HistoryManager.Core.Interfaces;

namespace HistoryManager.Core.Rules;

/// <summary>
/// 计算当前存储数据源的稳定标识键，用于隔离本地待上传队列及检测后台数据源切换。
/// </summary>
public static class StorageTargetKey
{
    public const string TursoProviderId = "turso";
    public const string MySqlProviderId = "mysql";

    public static string NormalizeProviderId(string? providerId) =>
        string.Equals(providerId?.Trim(), MySqlProviderId, StringComparison.OrdinalIgnoreCase)
            ? MySqlProviderId
            : TursoProviderId;

    public static string Compute(ConnectionSettings? settings)
    {
        if (settings is null)
            return string.Empty;

        var provider = NormalizeProviderId(settings.CloudProviderId);
        if (provider == MySqlProviderId)
        {
            if (string.IsNullOrWhiteSpace(settings.MysqlHost) ||
                string.IsNullOrWhiteSpace(settings.MysqlDatabase) ||
                string.IsNullOrWhiteSpace(settings.MysqlUsername))
            {
                return string.Empty;
            }

            var host = settings.MysqlHost.Trim().ToLowerInvariant();
            var port = settings.MysqlPort is > 0 and <= 65535 ? settings.MysqlPort : 3306;
            var db = settings.MysqlDatabase.Trim();
            var user = settings.MysqlUsername.Trim();
            return $"mysql:{user}@{host}:{port}/{db}";
        }

        if (string.IsNullOrWhiteSpace(settings.TursoUrl))
            return string.Empty;

        var raw = settings.TursoUrl.Trim();
        if (raw.StartsWith("libsql://", StringComparison.OrdinalIgnoreCase))
            raw = "https://" + raw["libsql://".Length..];

        if (Uri.TryCreate(raw, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
        {
            var portPart = uri.IsDefaultPort ? string.Empty : $":{uri.Port}";
            return $"turso:{uri.Host.ToLowerInvariant()}{portPart}";
        }

        return $"turso:{raw.ToLowerInvariant()}";
    }
}
