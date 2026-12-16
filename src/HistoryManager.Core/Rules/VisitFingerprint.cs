using System.Security.Cryptography;
using System.Text;
using HistoryManager.Core.Models;

namespace HistoryManager.Core.Rules;

public static class VisitFingerprint
{
    public static string Generate(Visit visit) =>
        Generate(visit.DeviceId, visit.Browser, visit.ProfileId, visit.RawVisitTime, visit.Url);

    public static string Generate(string device, string browser, string profile, string rawTime, string? url)
    {
        // Length prefixes keep field boundaries unambiguous even for arbitrary URLs.
        browser = browser.ToLowerInvariant();
        var key = string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"{device.Length}:{device}{browser.Length}:{browser}{profile.Length}:{profile}{rawTime.Length}:{rawTime}{url?.Length ?? -1}:{url}");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    }
}
