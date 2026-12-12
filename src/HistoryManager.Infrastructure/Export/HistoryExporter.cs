using System.Text;
using System.Text.Json;
using HistoryManager.Core.Interfaces;
using HistoryManager.Core.Models;
using HistoryManager.Core.Rules;

namespace HistoryManager.Infrastructure.Export;

public interface IHistoryExporter
{
    Task<int> ExportCsvAsync(string filePath, HistoryQuery baseQuery, CancellationToken ct = default);
    Task<int> ExportJsonAsync(string filePath, HistoryQuery baseQuery, CancellationToken ct = default);
}

/// <summary>
/// Streaming cursor-paginated exporter (UTF-8).
/// Protects CSV cells against spreadsheet formula injection (=, +, -, @, \t, \r).
/// </summary>
public sealed class HistoryExporter : IHistoryExporter
{
    private readonly IHistoryRepository _historyRepository;

    public HistoryExporter(IHistoryRepository historyRepository)
    {
        _historyRepository = historyRepository;
    }

    public async Task<int> ExportCsvAsync(string filePath, HistoryQuery baseQuery, CancellationToken ct = default)
    {
        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var count = 0;
        await using var writer = new StreamWriter(filePath, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        await writer.WriteLineAsync("visited_at_local,visited_at_utc_us,title,url,domain,browser,profile_id,device_id");

        HistoryCursor? cursor = null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var page = await _historyRepository.QueryAsync(baseQuery with { Cursor = cursor, Limit = 200 }, ct);
            foreach (var v in page.Items)
            {
                var localTime = TimestampConverter.ToLocalDateTimeOffset(v.VisitedAtUtcUs).ToString("yyyy-MM-dd HH:mm:ss zzz");
                var line = string.Join(",",
                    EscapeCsvCell(localTime),
                    v.VisitedAtUtcUs.ToString(),
                    EscapeCsvCell(v.Title),
                    EscapeCsvCell(v.Url),
                    EscapeCsvCell(v.Domain),
                    EscapeCsvCell(v.Browser),
                    EscapeCsvCell(v.ProfileId),
                    EscapeCsvCell(v.DeviceId));
                await writer.WriteLineAsync(line);
                count++;
            }

            if (!page.HasMore || page.NextCursor is null)
                break;
            cursor = page.NextCursor;
        }

        await writer.FlushAsync(ct);
        return count;
    }

    public async Task<int> ExportJsonAsync(string filePath, HistoryQuery baseQuery, CancellationToken ct = default)
    {
        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var count = 0;
        await using var fs = File.Create(filePath);
        await using var jsonWriter = new Utf8JsonWriter(fs, new JsonWriterOptions { Indented = true });

        jsonWriter.WriteStartArray();
        HistoryCursor? cursor = null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var page = await _historyRepository.QueryAsync(baseQuery with { Cursor = cursor, Limit = 200 }, ct);
            foreach (var v in page.Items)
            {
                JsonSerializer.Serialize(jsonWriter, v);
                count++;
            }

            if (!page.HasMore || page.NextCursor is null)
                break;
            cursor = page.NextCursor;
        }

        jsonWriter.WriteEndArray();
        await jsonWriter.FlushAsync(ct);
        return count;
    }

    public static string EscapeCsvCell(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return "\"\"";

        var safe = value;
        if (safe[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
        {
            safe = "'" + safe;
        }

        return "\"" + safe.Replace("\"", "\"\"") + "\"";
    }
}
