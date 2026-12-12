using HistoryManager.Core.Interfaces;
using HistoryManager.Core.Models;
using HistoryManager.Core.Rules;

namespace HistoryManager.Infrastructure.Settings;

public interface IInstallationIdentityService
{
    Task<(string DeviceId, string DeviceName)> GetOrCreateLocalIdentityAsync(string? preferredName = null, CancellationToken ct = default);
    Task<Device> RegisterCurrentDeviceAsync(string deviceName, CancellationToken ct = default);
}

/// <summary>
/// Manages the per-installation persistent UUID (never inferred from hostname or MAC address).
/// </summary>
public sealed class InstallationIdentityService : IInstallationIdentityService
{
    private readonly IConnectionSettingsStore _settingsStore;
    private readonly IDeviceRepository _deviceRepository;
    private readonly IWindowPlatform _windowPlatform;

    public InstallationIdentityService(
        IConnectionSettingsStore settingsStore,
        IDeviceRepository deviceRepository,
        IWindowPlatform windowPlatform)
    {
        _settingsStore = settingsStore;
        _deviceRepository = deviceRepository;
        _windowPlatform = windowPlatform;
    }

    public async Task<(string DeviceId, string DeviceName)> GetOrCreateLocalIdentityAsync(
        string? preferredName = null,
        CancellationToken ct = default)
    {
        var settings = await _settingsStore.LoadAsync(ct);
        var changed = false;

        var deviceId = settings.DeviceId;
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            deviceId = Guid.NewGuid().ToString("D");
            changed = true;
        }

        var deviceName = !string.IsNullOrWhiteSpace(preferredName)
            ? preferredName.Trim()
            : settings.DeviceName;

        if (string.IsNullOrWhiteSpace(deviceName))
        {
            deviceName = _windowPlatform.Platform == PlatformKind.MacOS ? "My Mac" : "My Windows PC";
            changed = true;
        }
        else if (!string.Equals(deviceName, settings.DeviceName, StringComparison.Ordinal))
        {
            changed = true;
        }

        if (changed)
        {
            await _settingsStore.SaveAsync(settings with { DeviceId = deviceId, DeviceName = deviceName }, ct);
        }

        return (deviceId, deviceName);
    }

    public async Task<Device> RegisterCurrentDeviceAsync(string deviceName, CancellationToken ct = default)
    {
        var (deviceId, resolvedName) = await GetOrCreateLocalIdentityAsync(deviceName, ct);
        var nowUtcUs = TimestampConverter.ToUnixUtcMicroseconds(DateTimeOffset.UtcNow);

        var existing = await _deviceRepository.GetAsync(deviceId, ct);
        var device = new Device(
            Id: deviceId,
            Name: resolvedName,
            Platform: _windowPlatform.Platform,
            CollectorsJson: existing?.CollectorsJson ?? "{}",
            SchemaVersion: 1,
            CreatedAtUtcUs: existing?.CreatedAtUtcUs ?? nowUtcUs,
            UpdatedAtUtcUs: nowUtcUs,
            LastSeenAtUtcUs: nowUtcUs,
            DisabledAtUtcUs: existing?.DisabledAtUtcUs);

        await _deviceRepository.UpsertAsync(device, ct);
        return device;
    }
}
