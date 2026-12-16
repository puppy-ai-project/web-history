using HistoryManager.Core.Interfaces;
using HistoryManager.Core.Models;
using HistoryManager.Infrastructure.Export;
using Xunit;

namespace HistoryManager.Tests;

public sealed class P3ExporterTests
{
    [Fact]
    public void EscapeCsvCell_NeutralizesFormulaInjection()
    {
        Assert.Equal("\"'=CMD|' /C calc'!A0\"", HistoryExporter.EscapeCsvCell("=CMD|' /C calc'!A0"));
        Assert.Equal("\"'+1+1\"", HistoryExporter.EscapeCsvCell("+1+1"));
        Assert.Equal("\"'-2+3\"", HistoryExporter.EscapeCsvCell("-2+3"));
        Assert.Equal("\"'@SUM(1+1)\"", HistoryExporter.EscapeCsvCell("@SUM(1+1)"));
        Assert.Equal("\"normal \"\"quoted\"\" text\"", HistoryExporter.EscapeCsvCell("normal \"quoted\" text"));
    }

    [Fact]
    public async Task ExportCsvAndJson_StreamsAcrossPages()
    {
        var csvPath = Path.Combine(Path.GetTempPath(), $"hm_exp_{Guid.NewGuid():N}.csv");
        var jsonPath = Path.Combine(Path.GetTempPath(), $"hm_exp_{Guid.NewGuid():N}.json");
        try
        {
            var repo = new FakePagedHistoryRepo();
            var exporter = new HistoryExporter(repo);

            var csvCount = await exporter.ExportCsvAsync(csvPath, new HistoryQuery());
            var jsonCount = await exporter.ExportJsonAsync(jsonPath, new HistoryQuery());

            Assert.Equal(2, csvCount);
            Assert.Equal(2, jsonCount);

            var csvText = await File.ReadAllTextAsync(csvPath);
            Assert.Contains("'=MALICIOUS()", csvText);
            Assert.Contains("https://example.com/2", csvText);

            var jsonText = await File.ReadAllTextAsync(jsonPath);
            Assert.Contains("https://example.com/1", jsonText);
            Assert.Contains("https://example.com/2", jsonText);
        }
        finally
        {
            if (File.Exists(csvPath)) File.Delete(csvPath);
            if (File.Exists(jsonPath)) File.Delete(jsonPath);
        }
    }

    private sealed class FakePagedHistoryRepo : IHistoryRepository
    {
        public Task InitializeSchemaAsync(CancellationToken ct = default, Action<long, long>? migrationProgress = null) => Task.CompletedTask;
        public Task CommitCollectorBatchAsync(string deviceId, string browser, string profileId, CollectorProfileState updatedState, IReadOnlyList<Visit> visits, CancellationToken ct = default) => Task.CompletedTask;
        public Task<int> SoftDeleteAsync(IReadOnlyList<string> visitIds, long deletedAtUtcUs, CancellationToken ct = default) => Task.FromResult(0);
        public Task<int> RestoreAsync(IReadOnlyList<string> ids, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<int> DeletePermanentlyAsync(IReadOnlyList<string> ids, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<int> EmptyTrashAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> GetDistinctBrowsersAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<string>>(["chrome"]);

        public Task<PagedResult<Visit>> QueryAsync(HistoryQuery query, CancellationToken ct = default)
        {
            if (query.Cursor is null)
            {
                var v1 = new Visit("v1", "d1", "chrome", "Default", "g1", 1, "13400", 2_000_000, "https://example.com/1", "=MALICIOUS()", "example.com", null, VisitSourceType.Local, 2_000_001, null);
                return Task.FromResult(new PagedResult<Visit>([v1], new HistoryCursor(2_000_000, "v1"), HasMore: true));
            }

            var v2 = new Visit("v2", "d1", "chrome", "Default", "g1", 2, "13401", 1_000_000, "https://example.com/2", "Safe Title", "example.com", null, VisitSourceType.Local, 1_000_001, null);
            return Task.FromResult(new PagedResult<Visit>([v2], null, HasMore: false));
        }
    }
}
