using HistoryManager.Core.Models;
using HistoryManager.Core.Rules;
using Xunit;

namespace HistoryManager.Tests;

public sealed class CoreRulesTests
{
    [Fact]
    public void BrowserTitleRemovesHiddenEdgesButPreservesInteriorJoiners()
    {
        const string prefix = "\u2063\u200b\ufeff\u202c\u2063\u200b\u2064\ufeff\u2064\u200d\ufeff\u200b\u200d\u2062\u2061\u2063\u200b\u200b\u202c\u2063\u2061\u200b\ufeff\u2062\u200c\u202c\u2064\u2064\u2064\u200c\u2063\u200b\u200d\u2063\ufeff\u2061\u2064\u200c\u200b\u2062\u2064\u200d\u2061\u2063\u200c\u200d\u200c\u2061\u2063";
        const string title = "软研生产发布计划2026 - 飞书云文档";
        Assert.Equal(title, BrowserTitle.Clean(prefix + title));
        const string joined = "👩\u200D💻 می\u200Cروم";
        Assert.Equal(joined, BrowserTitle.Clean("\uFEFF" + joined + "\u200B"));
        Assert.Equal("", BrowserTitle.Clean(prefix));
        Assert.Null(BrowserTitle.Clean(null));
    }

    [Fact]
    public void VisitIdGenerator_IsDeterministic_AndAvoidsDelimiterCollision()
    {
        var id1 = VisitIdGenerator.Generate("dev-1", "chrome", "Profile 1", "gen-a", 42);
        var id2 = VisitIdGenerator.Generate("dev-1", "CHROME", "Profile 1", "gen-a", 42);
        var id3 = VisitIdGenerator.Generate("dev-1", "chrome", "Profile 1", "gen-b", 42);

        Assert.Equal(id1, id2);
        Assert.NotEqual(id1, id3);
        Assert.Equal(64, id1.Length);

        // Delimiter collision check: ("a|b", "c") vs ("a", "b|c")
        var col1 = VisitIdGenerator.Generate("a|b", "c", "p", "g", 1);
        var col2 = VisitIdGenerator.Generate("a", "b|c", "p", "g", 1);
        Assert.NotEqual(col1, col2);
    }

    [Fact]
    public void TimestampConverter_ConvertsChromiumFirefoxSafariCorrectly()
    {
        // 2025-01-01T00:00:00Z in Unix microseconds = 1735689600_000_000
        const long expectedUnixUs = 1_735_689_600_000_000L;

        var chromiumRaw = expectedUnixUs + TimestampConverter.ChromiumEpochOffsetUs;
        Assert.Equal(expectedUnixUs, TimestampConverter.FromChromiumMicroseconds(chromiumRaw));

        Assert.Equal(expectedUnixUs, TimestampConverter.FromFirefoxMicroseconds(expectedUnixUs));

        var safariSeconds = (expectedUnixUs / 1_000_000.0) - TimestampConverter.SafariEpochOffsetSeconds;
        Assert.Equal(expectedUnixUs, TimestampConverter.FromSafariSeconds(safariSeconds));

        var utcDisplay = TimestampConverter.ToLocalDateTimeOffset(expectedUnixUs, TimeZoneInfo.Utc);
        Assert.Equal(2025, utcDisplay.Year);
        Assert.Equal(1, utcDisplay.Month);
        Assert.Equal(1, utcDisplay.Day);
    }

    [Fact]
    public void QuerySanitizer_EscapesLikeWildcards_AndValidatesUrls()
    {
        Assert.Equal(@"100\%\_test\\path", QuerySanitizer.EscapeLikePattern(@"100%_test\path"));

        Assert.True(QuerySanitizer.IsSafeHttpUrl("https://example.com/path?a=1"));
        Assert.True(QuerySanitizer.IsSafeHttpUrl("http://localhost:8080"));
        Assert.False(QuerySanitizer.IsSafeHttpUrl("javascript:alert(1)"));
        Assert.False(QuerySanitizer.IsSafeHttpUrl("file:///etc/passwd"));
        Assert.Equal("example.com", QuerySanitizer.ExtractDomain("https://Example.COM/foo"));
    }

    [Fact]
    public void CollectorCheckpointMerger_PreservesOtherBrowsersAndProfiles()
    {
        var initial = """{"firefox":{"default-release":{"profile_id":"default-release","generation":"g0","last_visit_id":10,"last_scan_at":100,"enabled":true}}}""";

        var merged = CollectorCheckpointMerger.MergeProfileState(
            initial,
            "chrome",
            "prof-uuid-1",
            new CollectorProfileState("prof-uuid-1", "gen-1", 500, 2000, true, new CollectorAnchor(500, "13400000")));

        Assert.Contains("firefox", merged);
        Assert.Contains("default-release", merged);
        Assert.Contains("chrome", merged);
        Assert.Contains("prof-uuid-1", merged);
        Assert.Contains("\"last_visit_id\":500", merged);
    }
}
