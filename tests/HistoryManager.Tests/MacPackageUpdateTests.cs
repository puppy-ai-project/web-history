using System.Runtime.InteropServices;
using System.Security.Cryptography;
using HistoryManager.App.Services;
using Xunit;

namespace HistoryManager.Tests;

public class MacPackageUpdateTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SelectsNativePkgAndRejectsDamagedDownloadsOrChangedFiles(bool corruptDownload)
    {
        if (!OperatingSystem.IsMacOS()) return;
        var arch = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "x64";
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            using var client = new HttpClient(new Releases(corruptDownload));
            var service = new AppUpdateService(client, "test/test", "1.0.0", folder.FullName);
            await service.CheckForUpdatesAsync();
            Assert.Equal($"HistoryManager-2.0.0-mac-{arch}.pkg", service.CurrentState.AssetFileName);
            await service.StartDownloadAsync();
            if (!corruptDownload)
            {
                Assert.Equal(AppUpdateStatus.Downloaded, service.CurrentState.Status);
                await File.WriteAllTextAsync(service.CurrentState.DownloadedFilePath!, "changed");
                await service.InstallAndRestartAsync(() => Assert.Fail("Unexpected application exit"));
            }
            Assert.Equal(AppUpdateStatus.Failed, service.CurrentState.Status);
            Assert.Contains("SHA-256", service.CurrentState.ErrorMessage);
        }
        finally { folder.Delete(true); }
    }

    private sealed class Releases(bool corrupt) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string[] names = ["HistoryManager-2.0.0-mac-arm64.zip", "HistoryManager-2.0.0-mac-x64.pkg",
                "HistoryManager-2.0.0-mac-arm64.pkg", "SHA256SUMS.txt"];
            var hash = Convert.ToHexString(SHA256.HashData("payload"u8));
            var body = request.RequestUri!.Segments.Last() switch
            {
                "latest" => System.Text.Json.JsonSerializer.Serialize(new
                {
                    tag_name = "v2.0.0", html_url = "https://example.invalid/release",
                    assets = names.Select(name => new { name, browser_download_url = "https://example.invalid/" + name })
                }),
                "SHA256SUMS.txt" => $"{hash}  {names[1]}\n{hash}  {names[2]}\n",
                _ => corrupt ? "invalid" : "payload"
            };
            return Task.FromResult(new HttpResponseMessage { Content = new StringContent(body) });
        }
    }
}
