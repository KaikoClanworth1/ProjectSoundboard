using ProjectSoundboard.Core.Storage;

namespace ProjectSoundboard.Audio;

public enum AudioHealth
{
    /// <summary>Everything is as the settings ask.</summary>
    Healthy,

    /// <summary>Something was wrong and has just been put right.</summary>
    Recovered,

    /// <summary>Something is wrong, an attempt was just made, and it did not take.</summary>
    Failing,

    /// <summary>Something is wrong and it is not yet time to try again.</summary>
    Waiting,

    /// <summary>Something is wrong and it is time to reopen. Do so, then say it was done.</summary>
    Due
}

/// <summary>
/// Keeps the outputs and the microphone the way the settings say they should be, after the
/// moment they were first opened.
///
/// Opening a device once and trusting it for the rest of the session is fine for a sound card
/// on a motherboard and wrong for nearly everything people actually use: a wireless headset
/// that is still waking up when the app starts, one that drops out for a second when it
/// changes mode, a USB microphone that gets unplugged. Each of those used to end the same way
/// — the device shown as selected, nothing coming out of it, and no way back except choosing
/// another device and then the right one again.
///
/// So this looks, about once a second, at whether what is running is what was asked for, and
/// has it reopened when it is not. It does not do the reopening itself: that has to happen
/// where the playing sounds and the rest of the app can be brought along, so it is handed in.
/// </summary>
public sealed class AudioSupervisor : IDisposable
{
    /// <summary>
    /// How long to leave it after each failed attempt. A device that is coming back is
    /// usually back within a second or two; one that is not coming back should not be
    /// hammered, or have the log filled on its account.
    /// </summary>
    private static readonly int[] RetryAfterMs = [1000, 2000, 4000, 8000, 15000, 30000];

    /// <summary>
    /// Windows announces a device before it can be opened, and announces it several times.
    /// Waiting a moment takes the whole burst as one event and lets the device settle.
    /// </summary>
    private const int SettleMs = 350;

    private readonly AudioEngine _engine;
    private readonly MicPassthrough _microphone;
    private readonly AudioDeviceService _devices;

    private long _notBefore;
    private int _failures;
    private bool _wasWrong;
    private bool _disposed;

    public AudioSupervisor(AudioEngine engine, MicPassthrough microphone, AudioDeviceService devices)
    {
        _engine = engine;
        _microphone = microphone;
        _devices = devices;

        _engine.OutputFaulted += OnSomethingHappened;
        _microphone.Faulted += OnSomethingHappened;
        _devices.DevicesChanged += OnSomethingHappened;
    }

    /// <summary>
    /// Raised, from whichever thread noticed, when it is worth looking sooner than the next
    /// regular look: a device dropped out, or Windows says the set of devices changed.
    /// </summary>
    public event EventHandler? LookNow;

    /// <summary>How many attempts in a row have failed. Zero when all is well.</summary>
    public int Failures => _failures;

    private void OnSomethingHappened(object? sender, EventArgs e)
    {
        if (_disposed) return;

        // Whatever was being waited for may just have arrived, so the wait is cut short —
        // to a moment from now rather than to nothing, for the reasons above.
        Volatile.Write(ref _notBefore, Environment.TickCount64 + SettleMs);
        Volatile.Write(ref _failures, 0);

        try { LookNow?.Invoke(this, EventArgs.Empty); }
        catch (Exception ex) { Log.Debug($"Audio supervisor listener threw: {ex.Message}"); }
    }

    /// <summary>
    /// Look, and have it put right if it is wrong, all in one go. For anything that can
    /// afford to wait while a device is reopened.
    /// </summary>
    /// <param name="reopen">
    /// Brings the outputs and the microphone back in line with the settings. Only called
    /// when something is wrong and it is time to try.
    /// </param>
    public AudioHealth Check(Action reopen)
    {
        var health = Look();
        if (health != AudioHealth.Due) return health;

        try
        {
            reopen();
        }
        catch (Exception ex)
        {
            // Opening a device that is half way through disappearing can throw from places
            // nobody thought to guard. It is retried either way.
            Log.Warn($"Reopening the audio devices failed: {ex.Message}");
        }

        return Reopened();
    }

    /// <summary>
    /// Look, without doing anything about it. Call about once a second, and when
    /// <see cref="LookNow"/> is raised, always from the same thread. <see cref="AudioHealth.Due"/>
    /// means reopen now — wherever that is best done — and then call <see cref="Reopened"/>.
    /// </summary>
    public AudioHealth Look()
    {
        if (_disposed) return AudioHealth.Healthy;

        if (!IsWrong())
        {
            var recovered = _wasWrong;

            _wasWrong = false;
            _failures = 0;

            return recovered ? AudioHealth.Recovered : AudioHealth.Healthy;
        }

        _wasWrong = true;

        return Environment.TickCount64 < Volatile.Read(ref _notBefore)
            ? AudioHealth.Waiting
            : AudioHealth.Due;
    }

    /// <summary>Say that a reopen was attempted, and find out whether it worked.</summary>
    public AudioHealth Reopened()
    {
        if (_disposed) return AudioHealth.Healthy;

        if (!IsWrong())
        {
            _wasWrong = false;
            _failures = 0;
            return AudioHealth.Recovered;
        }

        var wait = RetryAfterMs[Math.Min(_failures, RetryAfterMs.Length - 1)];

        _failures++;
        Volatile.Write(ref _notBefore, Environment.TickCount64 + wait);

        return AudioHealth.Failing;
    }

    // Both are asked every time, not one or the other: each keeps count of how long its
    // own device has been quiet, and skipping one would make it lose count.
    private bool IsWrong()
    {
        var outputs = _engine.NeedsAttention();
        var microphone = _microphone.NeedsAttention();

        return outputs || microphone;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _engine.OutputFaulted -= OnSomethingHappened;
        _microphone.Faulted -= OnSomethingHappened;
        _devices.DevicesChanged -= OnSomethingHappened;
    }
}
