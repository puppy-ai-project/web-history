using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using HistoryManager.Core.Interfaces;

namespace HistoryManager.Platform;

/// <summary>
/// Cross-platform OS secure credential store:
/// - macOS: Keychain via /usr/bin/security (generic password)
/// - Windows: Windows Credential Manager via advapi32.dll (CredWriteW / CredReadW / CredDeleteW)
/// Secrets are never written to plaintext files or logs.
/// </summary>
public sealed class OsCredentialStore : ICredentialStore
{
    private const string ServiceName = "HistoryManager";

    public Task SaveSecretAsync(string key, string secret, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(secret);

        if (OperatingSystem.IsMacOS())
        {
            return MacKeychainSaveAsync(key, secret, ct);
        }

        if (OperatingSystem.IsWindows())
        {
            WindowsCredWrite($"{ServiceName}:{key}", secret);
            return Task.CompletedTask;
        }

        throw new PlatformNotSupportedException("Secure credential storage is only supported on macOS and Windows.");
    }

    public Task<string?> GetSecretAsync(string key, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        if (OperatingSystem.IsMacOS())
        {
            return MacKeychainGetAsync(key, ct);
        }

        if (OperatingSystem.IsWindows())
        {
            return Task.FromResult(WindowsCredRead($"{ServiceName}:{key}"));
        }

        throw new PlatformNotSupportedException("Secure credential storage is only supported on macOS and Windows.");
    }

    public Task DeleteSecretAsync(string key, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        if (OperatingSystem.IsMacOS())
        {
            return MacKeychainDeleteAsync(key, ct);
        }

        if (OperatingSystem.IsWindows())
        {
            WindowsCredDelete($"{ServiceName}:{key}");
            return Task.CompletedTask;
        }

        throw new PlatformNotSupportedException("Secure credential storage is only supported on macOS and Windows.");
    }

    private static async Task MacKeychainSaveAsync(string account, string secret, CancellationToken ct)
    {
        // Pass secret via hex (-X) so arbitrary characters/newlines are handled safely.
        var hex = Convert.ToHexString(Encoding.UTF8.GetBytes(secret));
        var psi = new ProcessStartInfo("/usr/bin/security")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        psi.ArgumentList.Add("add-generic-password");
        psi.ArgumentList.Add("-U");
        psi.ArgumentList.Add("-s");
        psi.ArgumentList.Add(ServiceName);
        psi.ArgumentList.Add("-a");
        psi.ArgumentList.Add(account);
        psi.ArgumentList.Add("-X");
        psi.ArgumentList.Add(hex);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start macOS security tool.");
        await proc.WaitForExitAsync(ct);
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"macOS Keychain save failed with exit code {proc.ExitCode}.");
        }
    }

    private static async Task<string?> MacKeychainGetAsync(string account, CancellationToken ct)
    {
        var psi = new ProcessStartInfo("/usr/bin/security")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        psi.ArgumentList.Add("find-generic-password");
        psi.ArgumentList.Add("-s");
        psi.ArgumentList.Add(ServiceName);
        psi.ArgumentList.Add("-a");
        psi.ArgumentList.Add(account);
        psi.ArgumentList.Add("-w");

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start macOS security tool.");
        var stdout = await proc.StandardOutput.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);

        if (proc.ExitCode != 0)
            return null;

        var trimmed = stdout.TrimEnd('\r', '\n');
        // If stored as hex or UTF-8 string, security -w outputs the raw password string.
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }

    private static async Task MacKeychainDeleteAsync(string account, CancellationToken ct)
    {
        var psi = new ProcessStartInfo("/usr/bin/security")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        psi.ArgumentList.Add("delete-generic-password");
        psi.ArgumentList.Add("-s");
        psi.ArgumentList.Add(ServiceName);
        psi.ArgumentList.Add("-a");
        psi.ArgumentList.Add(account);

        using var proc = Process.Start(psi);
        if (proc is not null)
        {
            await proc.WaitForExitAsync(ct);
        }
    }

    #region Windows Credential Manager P/Invoke

    private const uint CredTypeGeneric = 1;
    private const uint CredPersistLocalMachine = 2;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeCredential
    {
        public uint Flags;
        public uint Type;
        public string TargetName;
        public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string? UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredWrite([In] ref NativeCredential userCredential, [In] uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredRead(string target, uint type, uint reservedFlag, out IntPtr credentialPtr);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredDelete(string target, uint type, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredFree", SetLastError = true)]
    private static extern void CredFree([In] IntPtr cred);

    private static void WindowsCredWrite(string target, string secret)
    {
        var bytes = Encoding.UTF8.GetBytes(secret);
        var blobPtr = Marshal.AllocCoTaskMem(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, blobPtr, bytes.Length);
            var cred = new NativeCredential
            {
                Type = CredTypeGeneric,
                TargetName = target,
                CredentialBlob = blobPtr,
                CredentialBlobSize = (uint)bytes.Length,
                Persist = CredPersistLocalMachine,
                UserName = ServiceName
            };
            if (!CredWrite(ref cred, 0))
            {
                throw new InvalidOperationException($"Windows CredWrite failed with error {Marshal.GetLastWin32Error()}.");
            }
        }
        finally
        {
            Marshal.FreeCoTaskMem(blobPtr);
        }
    }

    private static string? WindowsCredRead(string target)
    {
        if (!CredRead(target, CredTypeGeneric, 0, out var credPtr))
            return null;

        try
        {
            var cred = Marshal.PtrToStructure<NativeCredential>(credPtr);
            if (cred.CredentialBlob == IntPtr.Zero || cred.CredentialBlobSize == 0)
                return null;

            var bytes = new byte[cred.CredentialBlobSize];
            Marshal.Copy(cred.CredentialBlob, bytes, 0, bytes.Length);
            return Encoding.UTF8.GetString(bytes);
        }
        finally
        {
            CredFree(credPtr);
        }
    }

    private static void WindowsCredDelete(string target)
    {
        CredDelete(target, CredTypeGeneric, 0);
    }

    #endregion
}
