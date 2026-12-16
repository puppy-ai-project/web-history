using System.Security.Cryptography;
using System.Text;
using HistoryManager.Core.Interfaces;

namespace HistoryManager.Infrastructure.Sync;

/// <summary>Serialize startup migration across the UI and agent and share only counts.</summary>
public static class HistorySchemaStartup
{
    public static async Task InitializeAsync(IHistoryRepository repository, string target,
        CancellationToken ct, Action<long, long>? report = null)
    {
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "HistoryManager", "migrations");
        Directory.CreateDirectory(directory);
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(target)));
        var path = Path.Combine(directory, key);
        var started = Environment.TickCount64;
        FileStream owner;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                owner = File.Open(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                break;
            }
            catch (IOException) when (Environment.TickCount64 - started < 600000)
            {
                if (report != null)
                {
                    try
                    {
                        if (File.ReadAllText(path).Split('/') is [var left, var right]
                            && long.TryParse(left, out var done) && long.TryParse(right, out var total))
                            report(done, total);
                    }
                    catch (IOException) { /* Owner has not published the first batch yet. */ }
                }
                await Task.Delay(200, ct);
            }
        }

        using (owner)
        {
            try
            {
                Clear();
                await repository.InitializeSchemaAsync(ct, (done, total) =>
                {
                    report?.Invoke(done, total);
                    try
                    {
                        File.WriteAllText(path + ".tmp", $"{done}/{total}");
                        File.Move(path + ".tmp", path, true);
                    }
                    catch (IOException) { /* Progress is optional. */ }
                });
            }
            finally { Clear(); }
        }

        void Clear()
        {
            try { File.Delete(path); }
            catch (IOException) { }
        }
    }
}
