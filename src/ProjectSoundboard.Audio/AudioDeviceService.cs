using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using ProjectSoundboard.Core.Storage;

namespace ProjectSoundboard.Audio;

public enum DeviceKind
{
    Output,
    Input
}

public sealed class AudioDeviceInfo
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public DeviceKind Kind { get; init; }
    public bool IsDefault { get; init; }

    /// <summary>True when the name matches a known virtual audio cable driver.</summary>
    public bool IsVirtualCable { get; init; }

    public override string ToString() => Name;
}

/// <summary>
/// Enumerates WASAPI endpoints and watches for devices being plugged in or removed.
/// </summary>
public sealed class AudioDeviceService : IDisposable, IMMNotificationClient
{
    private readonly MMDeviceEnumerator _enumerator = new();
    private readonly System.Threading.Timer _announce;
    private readonly Lock _cacheGate = new();
    private readonly Dictionary<DeviceKind, IReadOnlyList<AudioDeviceInfo>> _cache = new();

    private bool _registered;
    private bool _disposed;

    /// <summary>
    /// Windows reports one device being plugged in as a run of notifications — added, state
    /// changed, default changed, once per role — a few milliseconds apart. Each used to set
    /// off its own full refresh of every device list in the app, on the interface thread.
    /// They are gathered up and passed on as one.
    /// </summary>
    private const int AnnounceAfterMs = 200;

    /// <summary>
    /// Name fragments used to spot a virtual microphone cable. The soundboard needs one of
    /// these as its output so that Discord/VRChat can pick it up as a microphone.
    /// </summary>
    private static readonly string[] VirtualCableHints =
    {
        "CABLE Input", "CABLE-A Input", "CABLE-B Input", "CABLE-C Input", "CABLE-D Input",
        "VB-Audio", "VB-Cable", "Voicemeeter Input", "Voicemeeter Aux Input",
        "Voicemeeter VAIO3 Input", "Virtual Audio Cable", "VoiceMeeter", "Line 1 (Virtual Audio Cable)",
        "Virtual Cable", "Soundboard Virtual"
    };

    private static readonly string[] VirtualCaptureHints =
    {
        "CABLE Output", "VB-Audio Virtual Cable", "Voicemeeter Out", "Virtual Audio Cable"
    };

    /// <summary>Raised when Windows reports a device added, removed or defaulted.</summary>
    public event EventHandler? DevicesChanged;

    public AudioDeviceService()
    {
        _announce = new System.Threading.Timer(_ =>
        {
            try { DevicesChanged?.Invoke(this, EventArgs.Empty); }
            catch (Exception ex) { Log.Debug($"DevicesChanged handler threw: {ex.Message}"); }
        }, null, Timeout.Infinite, Timeout.Infinite);

        try
        {
            _enumerator.RegisterEndpointNotificationCallback(this);
            _registered = true;
        }
        catch (Exception ex)
        {
            Log.Warn($"Device notifications unavailable: {ex.Message}");
        }
    }

    /// <summary>
    /// The devices of one kind that can be used right now.
    ///
    /// Remembered until Windows says something changed. Half a dozen parts of the app ask
    /// for this on every device change and on every visit to a settings page, and walking
    /// the list means a round trip into Windows for each device on it.
    /// </summary>
    public IReadOnlyList<AudioDeviceInfo> GetDevices(DeviceKind kind)
    {
        lock (_cacheGate)
        {
            if (_cache.TryGetValue(kind, out var known)) return known;
        }

        var listed = Enumerate(kind);

        // Not remembered if nothing came back: that is far more likely to be Windows being
        // asked at a bad moment than a machine with no audio devices at all.
        if (listed.Count > 0)
        {
            lock (_cacheGate) _cache[kind] = listed;
        }

        return listed;
    }

    private IReadOnlyList<AudioDeviceInfo> Enumerate(DeviceKind kind)
    {
        var flow = kind == DeviceKind.Output ? DataFlow.Render : DataFlow.Capture;
        var result = new List<AudioDeviceInfo>();

        string? defaultId = null;
        try
        {
            var def = _enumerator.GetDefaultAudioEndpoint(flow, Role.Multimedia);
            defaultId = def.ID;
        }
        catch { /* no device at all */ }

        try
        {
            foreach (var device in _enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active))
            {
                try
                {
                    var name = device.FriendlyName;
                    var hints = kind == DeviceKind.Output ? VirtualCableHints : VirtualCaptureHints;

                    result.Add(new AudioDeviceInfo
                    {
                        Id = device.ID,
                        Name = name,
                        Kind = kind,
                        IsDefault = device.ID == defaultId,
                        // Nothing here opens the device. Reading its format did — twice
                        // over, an audio client each time, for a number nothing used.
                        IsVirtualCable = hints.Any(h => name.Contains(h, StringComparison.OrdinalIgnoreCase))
                    });
                }
                catch (Exception ex)
                {
                    Log.Debug($"Skipping endpoint: {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error("Device enumeration failed", ex);
        }

        return result
            .OrderByDescending(d => d.IsVirtualCable)
            .ThenByDescending(d => d.IsDefault)
            .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>
    /// Devices already reported as unavailable, so it is said once rather than every time
    /// somebody looks. This is asked every second or so while a device is away.
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _reportedAway = new();

    /// <summary>
    /// Resolve a saved device id, falling back to the system default.
    ///
    /// A device Windows still remembers but that is unplugged or switched off counts as
    /// away, the same as one it has never heard of. Asking for it by id succeeds either way
    /// — Windows hands back the entry for a headset that is powered down quite happily —
    /// and it is only on trying to play through it that it fails. Treating that as present
    /// is what left the soundboard pointing at a headset that was not there, silent, until
    /// somebody chose another device and came back.
    /// </summary>
    public MMDevice? Resolve(string? deviceId, DeviceKind kind)
    {
        var flow = kind == DeviceKind.Output ? DataFlow.Render : DataFlow.Capture;

        if (!string.IsNullOrWhiteSpace(deviceId))
        {
            try
            {
                var device = _enumerator.GetDevice(deviceId);

                if (device.State == DeviceState.Active)
                {
                    if (_reportedAway.TryRemove(deviceId, out _))
                        Log.Info($"'{NameOf(device)}' is available again.");

                    return device;
                }

                if (_reportedAway.TryAdd(deviceId, 0))
                {
                    Log.Warn($"'{NameOf(device)}' is {Describe(device.State)}; " +
                             $"using the default {kind.ToString().ToLowerInvariant()} device until it is back.");
                }
            }
            catch (Exception ex)
            {
                if (_reportedAway.TryAdd(deviceId, 0))
                    Log.Warn($"Device {deviceId} unavailable: {ex.Message}");
            }
        }

        try { return _enumerator.GetDefaultAudioEndpoint(flow, Role.Multimedia); }
        catch (Exception ex)
        {
            if (_reportedAway.TryAdd("default:" + kind, 0))
                Log.Error($"No default {kind} device available", ex);

            return null;
        }
    }

    /// <summary>
    /// Whether a saved device is one that can be used right now. For telling somebody their
    /// headset is away, as opposed to quietly playing through something else.
    /// </summary>
    public bool IsAvailable(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return true;

        try { return _enumerator.GetDevice(deviceId).State == DeviceState.Active; }
        catch { return false; }
    }

    /// <summary>
    /// What a saved device is called, whether or not it is plugged in. Windows keeps the
    /// name of a device it has seen before, which is what lets a message say which headset
    /// is missing instead of quoting an id at somebody.
    /// </summary>
    public string? NameOf(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return null;

        try { return _enumerator.GetDevice(deviceId).FriendlyName; }
        catch { return null; }
    }

    private static string NameOf(MMDevice device)
    {
        try { return device.FriendlyName; }
        catch { return device.ID; }
    }

    private static string Describe(DeviceState state) => state switch
    {
        DeviceState.Unplugged => "unplugged",
        DeviceState.Disabled => "disabled in Windows",
        DeviceState.NotPresent => "not connected",
        _ => "not available"
    };

    /// <summary>Best guess at the virtual cable to use as the soundboard microphone.</summary>
    public AudioDeviceInfo? DetectVirtualMicrophone() =>
        GetDevices(DeviceKind.Output).FirstOrDefault(d => d.IsVirtualCable);

    /// <summary>True when any recognised virtual cable driver is installed.</summary>
    public bool HasVirtualCable() => DetectVirtualMicrophone() is not null;

    /// <summary>The capture endpoint that pairs with a virtual cable output, if present.</summary>
    public AudioDeviceInfo? DetectVirtualCaptureDevice() =>
        GetDevices(DeviceKind.Input).FirstOrDefault(d => d.IsVirtualCable);

    // ---- IMMNotificationClient -------------------------------------------

    public void OnDeviceStateChanged(string deviceId, DeviceState newState) => Raise();
    public void OnDeviceAdded(string pwstrDeviceId) => Raise();
    public void OnDeviceRemoved(string deviceId) => Raise();
    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId) => Raise();
    public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }

    private void Raise()
    {
        // What is known is out of date from this moment, even though saying so waits.
        lock (_cacheGate) _cache.Clear();

        if (_disposed) return;

        try { _announce.Change(AnnounceAfterMs, Timeout.Infinite); }
        catch (ObjectDisposedException) { /* shutting down */ }
    }

    public void Dispose()
    {
        _disposed = true;

        try
        {
            if (_registered) _enumerator.UnregisterEndpointNotificationCallback(this);
        }
        catch { /* ignore */ }

        _announce.Dispose();
        _enumerator.Dispose();
    }
}
