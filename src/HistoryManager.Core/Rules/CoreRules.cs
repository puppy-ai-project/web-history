using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HistoryManager.Core.Models;

namespace HistoryManager.Core.Rules;

/// <summary>
/// Deterministic SHA-256 hex ID generator for visits.
/// Identity = (device_id, browser, profile_id, database_generation, visit_id).
/// Never uses URL+time as a global unique key.
/// </summary>
public static class VisitIdGenerator
{
    public static string Generate(
        string deviceId,
        string browser,
        string profileId,
        string databaseGeneration,
        long visitId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(browser);
        ArgumentException.ThrowIfNullOrWhiteSpace(profileId);
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseGeneration);

        // Length-prefixed canonical encoding prevents delimiter collision.
        var canonical = string.Create(CultureInfo.InvariantCulture,
            $"{deviceId.Length}:{deviceId}|{browser.Length}:{browser.ToLowerInvariant()}|{profileId.Length}:{profileId}|{databaseGeneration.Length}:{databaseGeneration}|{visitId}");

        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexStringLower(bytes);
    }
}

/// <summary>
/// Browser timestamp conversions to/from Unix UTC microseconds (Int64).
/// </summary>
public static class TimestampConverter
{
    // Microseconds between 1601-01-01T00:00:00Z and 1970-01-01T00:00:00Z
    public const long ChromiumEpochOffsetUs = 11_644_473_600_000_000L;

    // Seconds between 1970-01-01T00:00:00Z and 2001-01-01T00:00:00Z
    public const long SafariEpochOffsetSeconds = 978_307_200L;

    public static long FromChromiumMicroseconds(long chromiumVisitTime)
        => chromiumVisitTime - ChromiumEpochOffsetUs;

    public static long FromFirefoxMicroseconds(long firefoxVisitDate)
        => firefoxVisitDate;

    public static long FromSafariSeconds(double safariVisitTimeSeconds)
        => (long)Math.Round((safariVisitTimeSeconds + SafariEpochOffsetSeconds) * 1_000_000.0, MidpointRounding.AwayFromZero);

    public static DateTimeOffset ToLocalDateTimeOffset(long unixUtcUs, TimeZoneInfo? timeZone = null)
    {
        var tz = timeZone ?? TimeZoneInfo.Local;
        var utcTicks = DateTimeOffset.UnixEpoch.Ticks + (unixUtcUs * 10L);
        var utc = new DateTimeOffset(utcTicks, TimeSpan.Zero);
        return TimeZoneInfo.ConvertTime(utc, tz);
    }

    public static long ToUnixUtcMicroseconds(DateTimeOffset dto)
        => (dto.ToUniversalTime().Ticks - DateTimeOffset.UnixEpoch.Ticks) / 10L;
}

/// <summary>
/// SQL LIKE wildcard escaping and URL safety checks.
/// </summary>
public static class QuerySanitizer
{
    public static string EscapeLikePattern(string input, char escapeChar = '\\')
    {
        if (string.IsNullOrEmpty(input))
            return string.Empty;

        var sb = new StringBuilder(input.Length + 4);
        foreach (var ch in input)
        {
            if (ch == escapeChar || ch == '%' || ch == '_')
            {
                sb.Append(escapeChar);
            }
            sb.Append(ch);
        }
        return sb.ToString();
    }

    public static bool IsSafeHttpUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return false;

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
            return false;

        return uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            || uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
    }

    public static string? ExtractDomain(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;

        return Uri.TryCreate(url, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host)
            ? uri.Host.ToLowerInvariant()
            : null;
    }
}

/// <summary>
/// Merges a single collector/profile checkpoint into the device's collectors JSON
/// without overwriting other browsers or profiles.
/// </summary>
public static class CollectorCheckpointMerger
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = false
    };

    public static string MergeProfileState(
        string? existingCollectorsJson,
        string browser,
        string profileId,
        CollectorProfileState state)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(browser);
        ArgumentException.ThrowIfNullOrWhiteSpace(profileId);

        JsonObject root;
        if (string.IsNullOrWhiteSpace(existingCollectorsJson))
        {
            root = new JsonObject();
        }
        else
        {
            var parsed = JsonNode.Parse(existingCollectorsJson);
            root = parsed as JsonObject ?? new JsonObject();
        }

        var browserKey = browser.ToLowerInvariant();
        if (root[browserKey] is not JsonObject browserObj)
        {
            browserObj = new JsonObject();
            root[browserKey] = browserObj;
        }

        var profileNode = new JsonObject
        {
            ["profile_id"] = state.ProfileId,
            ["generation"] = state.Generation,
            ["last_visit_id"] = state.LastVisitId,
            ["last_scan_at"] = state.LastScanAtUtcUs,
            ["enabled"] = state.Enabled
        };

        if (state.DisplayName is not null)
        {
            profileNode["display_name"] = state.DisplayName;
        }

        if (state.Anchor is not null)
        {
            profileNode["anchor"] = new JsonObject
            {
                ["id"] = state.Anchor.Id,
                ["raw_time"] = state.Anchor.RawTime,
                ["fingerprint"] = state.Anchor.Fingerprint,
                ["file_created_ticks"] = state.Anchor.FileCreatedTicks
            };
        }

        browserObj[profileId] = profileNode;
        return root.ToJsonString(JsonOptions);
    }
}
