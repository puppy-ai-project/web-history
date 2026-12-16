using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HistoryManager.Infrastructure.Turso;

public enum TursoErrorKind
{
    None,
    AuthFailed,
    RateLimited,
    TransientServer,
    Network,
    SqlError,
    InvalidResponse
}

public sealed class TursoException : Exception
{
    public TursoErrorKind Kind { get; }
    public int? HttpStatusCode { get; }
    public TimeSpan? RetryAfter { get; }

    public TursoException(
        TursoErrorKind kind,
        string message,
        int? httpStatusCode = null,
        TimeSpan? retryAfter = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
        HttpStatusCode = httpStatusCode;
        RetryAfter = retryAfter;
    }
}

public sealed class TursoArg
{
    [JsonPropertyName("type")]
    public string Type { get; }

    [JsonPropertyName("value")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public object? Value { get; }

    private TursoArg(string type, object? value)
    {
        Type = type;
        Value = value;
    }

    public static TursoArg Null() => new("null", null);
    public static TursoArg Text(string? value) => value is null ? Null() : new("text", value);
    public static TursoArg Integer(long? value) => value is null ? Null() : new("integer", value.Value.ToString(CultureInfo.InvariantCulture));
    public static TursoArg Float(double? value) => value is null ? Null() : new("float", value.Value);
    public static TursoArg Blob(byte[]? value) => value is null ? Null() : new("blob", Convert.ToBase64String(value));
}

public sealed record TursoStatement(string Sql, IReadOnlyList<TursoArg>? Args = null);

public sealed record TursoExecuteResult(
    IReadOnlyList<string> Columns,
    IReadOnlyList<IReadOnlyList<string?>> Rows,
    long AffectedRowCount);

public static class TursoUriValidator
{
    /// <summary>
    /// Validates and normalizes a user-supplied Turso URL (libsql:// or https://)
    /// into the HTTPS /v2/pipeline endpoint.
    /// Rejects non-HTTPS schemes, embedded credentials, and invalid hosts.
    /// </summary>
    public static Uri NormalizeToPipelineUri(string rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
            throw new ArgumentException("Turso database URL cannot be empty.", nameof(rawUrl));

        var trimmed = rawUrl.Trim();
        if (trimmed.StartsWith("libsql://", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = "https://" + trimmed["libsql://".Length..];
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            throw new ArgumentException("Invalid Turso database URL format.", nameof(rawUrl));

        if (!uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Turso database URL must use https:// or libsql://.", nameof(rawUrl));

        if (!string.IsNullOrEmpty(uri.UserInfo))
            throw new ArgumentException("Turso database URL must not contain embedded credentials.", nameof(rawUrl));

        if (string.IsNullOrWhiteSpace(uri.Host))
            throw new ArgumentException("Turso database URL must contain a valid host.", nameof(rawUrl));

        var builder = new UriBuilder(uri)
        {
            Path = "/v2/pipeline",
            Query = string.Empty,
            Fragment = string.Empty
        };

        return builder.Uri;
    }
}

public static class TursoSchema
{
    /// <summary>
    /// Strictly two core business tables (devices, visits) and three partial indexes,
    /// matching TECHNICAL_DESIGN.md Section 4.
    /// </summary>
    public static readonly IReadOnlyList<string> InitializeStatements =
    [
        """
        CREATE TABLE IF NOT EXISTS devices (
         id TEXT PRIMARY KEY,
         name TEXT NOT NULL,
         platform TEXT NOT NULL CHECK(platform IN ('windows','macos')),
         collectors TEXT NOT NULL DEFAULT '{}',
         schema_version INTEGER NOT NULL DEFAULT 1,
         created_at INTEGER NOT NULL,
         updated_at INTEGER NOT NULL,
         last_seen_at INTEGER,
         disabled_at INTEGER
        )
        """,
        """
        CREATE TABLE IF NOT EXISTS visits (
         id TEXT PRIMARY KEY,
         device_id TEXT NOT NULL REFERENCES devices(id),
         browser TEXT NOT NULL,
         profile_id TEXT NOT NULL,
         database_generation TEXT NOT NULL,
         visit_id INTEGER NOT NULL,
         raw_visit_time TEXT NOT NULL,
         visited_at INTEGER NOT NULL,
         url TEXT,
         title TEXT,
         domain TEXT,
         duration_us INTEGER,
         source_type TEXT NOT NULL DEFAULT 'local',
         created_at INTEGER NOT NULL,
         deleted_at INTEGER,
         is_recoverable INTEGER NOT NULL DEFAULT 0,
         collector_version TEXT,
         visit_fingerprint TEXT,
         UNIQUE(device_id,browser,profile_id,database_generation,visit_id)
        )
        """,
        "CREATE INDEX IF NOT EXISTS idx_visits_device_time ON visits(device_id,visited_at DESC,id DESC) WHERE deleted_at IS NULL",
        "CREATE INDEX IF NOT EXISTS idx_visits_time ON visits(visited_at DESC,id DESC) WHERE deleted_at IS NULL",
        "CREATE INDEX IF NOT EXISTS idx_visits_domain ON visits(domain,visited_at DESC) WHERE deleted_at IS NULL",
        """
        CREATE TABLE IF NOT EXISTS favorite_groups (
         id TEXT PRIMARY KEY,
         name TEXT NOT NULL,
         is_default INTEGER NOT NULL DEFAULT 0,
         created_at INTEGER NOT NULL,
         updated_at INTEGER NOT NULL
        )
        """,
        """
        INSERT OR IGNORE INTO favorite_groups (id, name, is_default, created_at, updated_at)
        VALUES ('default', '默认分组', 1, 0, 0)
        """,
        """
        CREATE TABLE IF NOT EXISTS favorites (
         id TEXT PRIMARY KEY,
         visit_id TEXT,
         group_id TEXT NOT NULL DEFAULT 'default',
         custom_title TEXT NOT NULL,
         original_title TEXT,
         url TEXT NOT NULL,
         domain TEXT,
         browser TEXT NOT NULL,
         profile_id TEXT NOT NULL,
         device_id TEXT NOT NULL,
         visited_at INTEGER NOT NULL,
         favorited_at INTEGER NOT NULL,
         updated_at INTEGER NOT NULL
        )
        """,
        "CREATE INDEX IF NOT EXISTS idx_favorites_favorited_at ON favorites(favorited_at DESC, id DESC)",
        "CREATE INDEX IF NOT EXISTS idx_favorites_group_time ON favorites(group_id, favorited_at DESC, id DESC)",
        "CREATE INDEX IF NOT EXISTS idx_favorites_visit_id ON favorites(visit_id)"
    ];
}
