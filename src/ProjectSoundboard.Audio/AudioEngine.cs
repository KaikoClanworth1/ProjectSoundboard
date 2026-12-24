using NAudio.Wave;
using ProjectSoundboard.Audio.Playback;
using ProjectSoundboard.Core.Models;
using ProjectSoundboard.Core.Storage;

namespace ProjectSoundboard.Audio;

/// <summary>Where a triggered sound should be heard.</summary>
[Flags]
public enum PlayTarget
{
    None = 0,
    /// <summary>The virtual cable that voice apps see as a microphone.</summary>
    VirtualMic = 1,
    /// <summary>The user's own headphones or speakers.</summary>
    Monitor = 2,
    Both = VirtualMic | Monitor
}

/// <summary>
/// The heart of the soundboard: owns both output buses, decides which voices get created
/// for a trigger, and keeps everything in sync with the user's settings.
/// </summary>
public sealed class AudioEngine : IDisposable
{
    private readonly SettingsService _settings;
    private readonly AudioDeviceService _devices;
    private readonly List<PlaybackHandle> _active = new();
    private readonly Lock _gate = new();
    private readonly System.Threading.Timer _tick;

    private bool _disposed;

    public AudioEngine(SettingsService settings, AudioDeviceService devices)
    {
        _settings = settings;
        _devices = devices;

        VirtualMicBus = new OutputBus("Virtual mic");
        MonitorBus = new OutputBus("Monitor");

        VirtualMicBus.Faulted += (_, _) => OutputFaulted?.Invoke(this, EventArgs.Empty);
        MonitorBus.Faulted += (_, _) => OutputFaulted?.Invoke(this, EventArgs.Empty);

        // Drives progress bars and prunes finished handles.
        // Same reasoning as the library's debounce: this is a pool thread, and anything that
        // escapes here ends the process instead of being caught. Ten times a second is a lot
        // of chances for something to go wrong once.
        _tick = new System.Threading.Timer(_ =>
        {
            try
            {
                Tick();
            }
            catch (Exception ex)
            {
                Log.Error("Playback tick failed", ex);
            }
        }, null, 100, 100);
    }

    public OutputBus VirtualMicBus { get; }
    public OutputBus MonitorBus { get; }
    public SoundCache Cache { get; } = new();

    /// <summary>Raised when a sound starts, stops or finishes.</summary>
    public event EventHandler? PlaybackChanged;

    /// <summary>
    /// Raised from the audio thread when an output device stops on its own. Nothing is
    /// reopened here: that has to happen where the rest of the app can be kept in step.
    /// </summary>
    public event EventHandler? OutputFaulted;

    /// <summary>Raised ~10x/second while anything is playing, for progress UI.</summary>
    public event EventHandler? Tick10Hz;

    /// <summary>Raised when a sound could not be played, with a user-facing reason.</summary>
    public event EventHandler<string>? PlaybackFailed;

    public bool SoundboardMuted { get; set; }

    public IReadOnlyList<PlaybackHandle> Active
    {
        get { lock (_gate) return _active.ToArray(); }
    }

    public bool IsAnythingPlaying
    {
        get { lock (_gate) return _active.Count > 0; }
    }

    /// <summary>
    /// True when the virtual microphone and the monitor are the same Windows device, so
    /// anything sent to both would be heard twice. Surfaced in the audio settings page.
    /// </summary>
    public bool OutputsShareDevice =>
        VirtualMicBus.IsRunning && MonitorBus.IsRunning &&
        VirtualMicBus.DeviceId is not null &&
        VirtualMicBus.DeviceId == MonitorBus.DeviceId;

    /// <summary>Combined round-trip estimate shown in the audio settings page.</summary>
    public int EstimatedLatencyMs
    {
        get
        {
            var buffer = VirtualMicBus.IsRunning ? VirtualMicBus.LatencyMs : MonitorBus.LatencyMs;
            // WASAPI shared mode adds roughly one extra period on top of our buffer.
            return buffer + Math.Max(3, buffer / 2);
        }
    }

    // -----------------------------------------------------------------------
    // Device lifecycle
    // -----------------------------------------------------------------------

    /// <summary>Open (or reopen) both buses from the current settings.</summary>
    public void ApplyAudioSettings()
    {
        // One at a time. A device being reopened in the background because it dropped out
        // and somebody changing a setting can now land on the same moment.
        lock (_applyGate) ApplyAudioSettingsCore();
    }

    private readonly Lock _applyGate = new();

    private void ApplyAudioSettingsCore()
    {
        var audio = _settings.Settings.Audio;
        var perf = _settings.Settings.Performance;

        var (sampleRate, channels, latency) = WantedFormat();

        Cache.Configure(sampleRate, channels);

        // The audio cache, from the audio cache setting. This read ImageCacheMb, so moving
        // the artwork slider quietly resized the sound cache and the sound cache's own
        // setting did nothing at all.
        Cache.BudgetBytes = Math.Max(16, perf.SoundCacheMb) * 1024L * 1024L;
        Cache.MaxCacheableSeconds = Math.Clamp(perf.MaxCachedSoundSeconds, 1, 600);

        // Only restart a bus whose configuration actually changed. Starting a bus stops it
        // first, which kills whatever it is playing — so unconditionally restarting both
        // meant that turning off the monitor also cut the sound on the virtual mic.
        ApplyToBus(VirtualMicBus, audio.VirtualMicEnabled, audio.VirtualMicDeviceId);
        ApplyToBus(MonitorBus, audio.MonitorEnabled, audio.MonitorDeviceId);

        void ApplyToBus(OutputBus bus, bool enabled, string? deviceId)
        {
            if (!enabled)
            {
                bus.Stop();
                return;
            }

            var device = _devices.Resolve(deviceId, DeviceKind.Output);

            // Left alone only if it is right and alive. A bus on the right device that has
            // stopped taking audio matches every setting and plays nothing.
            bool stalled;
            lock (_stalled) stalled = _stalled.Remove(bus);

            if (bus.Matches(device?.ID, sampleRate, channels, latency) && !stalled) return;

            bus.Start(device, sampleRate, channels, latency);
        }

        VirtualMicBus.Volume = audio.VirtualMicVolume * audio.MasterVolume;
        MonitorBus.Volume = audio.MonitorVolume * audio.MasterVolume;

        ApplyProcessingSettings();
    }

    private (int SampleRate, int Channels, int Latency) WantedFormat()
    {
        var audio = _settings.Settings.Audio;

        var sampleRate = audio.SampleRate is 44100 or 48000 or 96000 ? audio.SampleRate : 48000;
        var channels = audio.Channels is 1 or 2 ? audio.Channels : 2;

        // Low latency mode requests the smallest buffer we are willing to ask for.
        var latency = audio.LowLatencyMode
            ? Math.Clamp(audio.BufferSizeMs, 5, 40)
            : Math.Clamp(audio.BufferSizeMs, 10, 200);

        return (sampleRate, channels, latency);
    }

    /// <summary>Buses found to have stopped taking audio, to be reopened on the next apply.</summary>
    private readonly HashSet<OutputBus> _stalled = new();

    /// <summary>
    /// Whether the outputs are not what the settings ask for: a device that dropped out, one
    /// that failed to open, one that has gone quiet, or the chosen device coming back while
    /// a stand-in is being used. Call it about once a second, from the thread that applies
    /// settings; when it says yes, <see cref="ApplyAudioSettings"/> puts it right.
    ///
    /// A bus with nothing at all to open is not a reason — there is no device, so there is
    /// nothing to do until one appears, and that arrives as a device change of its own.
    /// </summary>
    public bool NeedsAttention()
    {
        if (_disposed) return false;

        var audio = _settings.Settings.Audio;
        var (sampleRate, channels, latency) = WantedFormat();

        var mic = Wrong(VirtualMicBus, audio.VirtualMicEnabled, audio.VirtualMicDeviceId);
        var monitor = Wrong(MonitorBus, audio.MonitorEnabled, audio.MonitorDeviceId);

        return mic || monitor;

        bool Wrong(OutputBus bus, bool enabled, string? deviceId)
        {
            if (!enabled) return bus.IsRunning;

            if (bus.CheckStalled())
            {
                bool first;
                lock (_stalled) first = _stalled.Add(bus);

                if (first)
                    Log.Warn($"{bus.Name} bus on '{bus.DeviceName}' has stopped taking audio; reopening it.");

                return true;
            }

            var device = _devices.Resolve(deviceId, DeviceKind.Output);
            if (device is null) return bus.IsRunning;

            return !bus.Matches(device.ID, sampleRate, channels, latency);
        }
    }

    /// <summary>Push EQ / dynamics settings into both buses without reopening devices.</summary>
    public void ApplyProcessingSettings()
    {
        var audio = _settings.Settings.Audio;

        foreach (var bus in new[] { VirtualMicBus, MonitorBus })
        {
            if (bus.Limiter is { } limiter)
            {
                limiter.Enabled = audio.LimiterEnabled;
                limiter.ThresholdDb = audio.LimiterThresholdDb;
            }

            if (bus.Compressor is { } comp)
            {
                comp.Enabled = audio.CompressorEnabled;
                comp.ThresholdDb = audio.CompressorThresholdDb;
                comp.Ratio = audio.CompressorRatio;
                comp.AttackMs = audio.CompressorAttackMs;
                comp.ReleaseMs = audio.CompressorReleaseMs;
                comp.MakeupGainDb = audio.CompressorMakeupDb;
            }

            if (bus.Equalizer is { } eq)
            {
                eq.Enabled = audio.EqEnabled;
                eq.SetBands(audio.EqBandsDb);
            }
        }

        VirtualMicBus.Volume = audio.VirtualMicVolume * audio.MasterVolume;
        MonitorBus.Volume = audio.MonitorVolume * audio.MasterVolume;
    }

    // -----------------------------------------------------------------------
    // Playback
    // -----------------------------------------------------------------------

    /// <summary>
    /// Trigger a sound. Returns null when nothing could be started (missing file,
    /// unsupported codec, or the simultaneous-sound cap was reached).
    /// </summary>
    public PlaybackHandle? Play(SoundEntry entry, PlayTarget target = PlayTarget.Both)
    {
        if (_disposed) return null;

        // Choosing a sound is deciding what plays. Anything still being held for an output
        // to come back is let go rather than turning up later on top of this.
        lock (_gate) _parked.Clear();

        var playback = _settings.Settings.Playback;

        if (!File.Exists(entry.FilePath))
        {
            Fail($"'{entry.DisplayName}' could not be found on disk.");
            return null;
        }

        // ---- playback mode ------------------------------------------------
        switch (playback.Mode)
        {
            case PlaybackMode.Solo:
                StopAll(playback.GlobalFadeOutMs);
                break;

            case PlaybackMode.Restart:
            {
                var existing = Active.FirstOrDefault(h => h.SoundId == entry.Id);
                if (existing is not null)
                {
                    existing.Restart();
                    PlaybackChanged?.Invoke(this, EventArgs.Empty);
                    return existing;
                }
                break;
            }

            case PlaybackMode.Overlap:
                if (playback.StopOnSecondPress)
                {
                    var existing = Active.FirstOrDefault(h => h.SoundId == entry.Id);
                    if (existing is not null)
                    {
                        existing.Stop(playback.GlobalFadeOutMs);
                        return null;
                    }
                }
                break;
        }

        lock (_gate)
        {
            if (_active.Count >= Math.Max(1, playback.MaxSimultaneousSounds))
            {
                // Steal the oldest voice rather than refusing to play — a soundboard
                // that silently ignores a key press feels broken.
                var oldest = _active.OrderBy(h => h.StartedUtc).First();
                oldest.Stop(20);
            }
        }

        return StartVoices(entry, target);
    }

    /// <summary>
    /// Open voices for a sound on whichever buses are running, with none of the playback-mode
    /// rules. Play decides whether a sound should start; this is only how it starts. Moving a
    /// sound that is already playing onto new outputs needs exactly that and nothing more:
    /// Restart mode would find the old copy and rewind it, and stop-on-second-press would
    /// take the move for a second press and stop it.
    /// </summary>
    private PlaybackHandle? StartVoices(SoundEntry entry, PlayTarget target)
    {
        var settings = new VoiceSettings
        {
            Volume = entry.Volume,
            Speed = entry.Speed,
            Loop = entry.Loop,
            FadeInMs = entry.FadeInMs,
            FadeOutMs = entry.FadeOutMs,
            TrimStartMs = entry.TrimStartMs,
            TrimEndMs = entry.TrimEndMs,
            Normalize = entry.Normalize,
            PeakAmplitude = entry.PeakAmplitude
        };

        var handle = new PlaybackHandle(entry.Id, entry.FilePath, entry.DisplayName)
        {
            IsPreview = target == PlayTarget.Monitor
        };
        var started = false;

        if (target.HasFlag(PlayTarget.VirtualMic) && VirtualMicBus.IsRunning)
            started |= AddVoice(handle, VirtualMicBus, entry.FilePath, settings, entry.DurationSeconds);

        // If both buses ended up on the same physical device — which is what happens by
        // default when no virtual cable is installed — sending the sound to both puts two
        // copies a few milliseconds apart into the same ears. That comb-filters, and the
        // result is the hollow, "playing in a cave" sound. One copy is enough.
        var wouldDoubleUp = started && OutputsShareDevice;

        if (target.HasFlag(PlayTarget.Monitor) && MonitorBus.IsRunning && !wouldDoubleUp)
            started |= AddVoice(handle, MonitorBus, entry.FilePath, settings, entry.DurationSeconds);

        if (!started)
        {
            Fail(VirtualMicBus.IsRunning || MonitorBus.IsRunning
                ? $"'{entry.DisplayName}' could not be decoded."
                : "No output device is running. Check Audio settings.");
            return null;
        }

        if (SoundboardMuted) handle.SetExternalGain(0f);

        lock (_gate) _active.Add(handle);

        handle.Completed += (_, _) =>
        {
            lock (_gate) _active.Remove(handle);

            // Not here. This is raised from inside the mixer, on the thread that feeds the
            // sound card, and closing a streamed sound means waiting for its decoder thread
            // to finish and its file to close. Doing that here made the sound card wait
            // too — at the exact moment one sound ends and, usually, another begins.
            ThreadPool.QueueUserWorkItem(static state => ((PlaybackHandle)state!).DisposeVoices(), handle);

            PlaybackChanged?.Invoke(this, EventArgs.Empty);
        };

        PlaybackChanged?.Invoke(this, EventArgs.Empty);
        return handle;
    }

    /// <summary>Play only through the monitor, used by the editor's preview button.</summary>
    public PlaybackHandle? Preview(SoundEntry entry) => Play(entry, PlayTarget.Monitor);

    /// <summary>A sound moved onto new outputs, and the handle it moved from.</summary>
    public sealed record Moved(PlaybackHandle From, PlaybackHandle To);

    /// <summary>
    /// Change the outputs, and take whatever is playing along with them.
    ///
    /// A bus only restarts when its own device changed, so switching preset left a song in
    /// one of two states, both wrong: cut off on the bus that moved, or carrying on through
    /// the old device on the one that did not, until somebody picked a new song. Each sound
    /// is picked back up on the new outputs from the moment it had reached, paused if it was
    /// paused.
    ///
    /// Only when the outputs really moved. A preset that changes levels and nothing else
    /// reaches a playing sound already, and restarting it for nothing would be a hiccup.
    /// </summary>
    public IReadOnlyList<Moved> Reroute(Action reconfigure, Func<string, SoundEntry?> find)
    {
        var ticket = BeginReroute();
        reconfigure();
        return CompleteReroute(ticket, find);
    }

    /// <summary>What was playing, and where it was going, at the moment a change began.</summary>
    public sealed class RerouteTicket
    {
        internal RerouteTicket() { }

        internal List<Parked> Playing { get; init; } = new();
        internal (bool, string?, int, bool, string?, int) Before { get; init; }
    }

    /// <summary>
    /// The first half of <see cref="Reroute"/>, for when the change in the middle is made
    /// somewhere else. Reopening a device can take seconds — a Bluetooth headset that is
    /// half way through reconnecting will sit there — and when that happens by itself, with
    /// nobody having asked for it, it must not be the interface that waits.
    /// </summary>
    public RerouteTicket BeginReroute() => new()
    {
        // Where each one had got to, read before anything moves: a restarted bus throws its
        // voices away, and a voice that has gone has no position left to ask for.
        Playing = Active
            .Where(h => !h.IsCompleted)
            .Select(h => new Parked(h, h.SoundId, h.FurthestPositionSeconds, h.IsPaused, h.IsPreview, Environment.TickCount64))
            .ToList(),

        Before = Routing()
    };

    /// <summary>The second half: pick up, on the outputs as they now are, what was playing.</summary>
    public IReadOnlyList<Moved> CompleteReroute(RerouteTicket ticket, Func<string, SoundEntry?> find)
    {
        var before = ticket.Before;

        // A sound that was still coming out of an output that did not change has moved on
        // while the other one was being reopened. Its copy on the output that went is
        // frozen where it stopped, so whichever is further is where it really is.
        var playing = ticket.Playing
            .Select(p => p with { At = Math.Max(p.At, p.From.FurthestPositionSeconds) })
            .ToList();

        List<Parked> waiting;
        lock (_gate)
        {
            // Sounds that were playing when the outputs went, and have had nowhere to go
            // since. Not for ever: a song picking itself up an hour after the headset was
            // switched off is not carrying on, it is a surprise.
            _parked.RemoveAll(w => Environment.TickCount64 - w.Since > ParkedForMs);
            waiting = _parked.ToList();
        }

        if (playing.Count == 0 && waiting.Count == 0) return [];
        if (Routing() == before) return [];

        var moved = new List<Moved>();
        var stillWaiting = new List<Parked>();
        var somewhereToPlay = VirtualMicBus.IsRunning || MonitorBus.IsRunning;

        foreach (var sound in playing.Concat(waiting))
        {
            sound.From.Stop(0);

            // A bus that died took its voices with it without telling them. Stopping asks
            // nicely and nothing is left to hear it, so the old copy is ended outright —
            // otherwise it sits in the list as a sound that is playing for ever.
            sound.From.Abandon();

            // Nothing is running to play it on. The device may be a moment from coming
            // back, so the sound is kept — where it had got to and all — rather than lost
            // to one failed attempt at reopening.
            if (!somewhereToPlay)
            {
                stillWaiting.Add(sound);
                continue;
            }

            var entry = find(sound.SoundId);
            if (entry is null || !File.Exists(entry.FilePath)) continue;

            // A preview was only ever in the user's own ears, and moving it must not be how
            // it gets broadcast.
            var handle = StartVoices(entry, sound.Preview ? PlayTarget.Monitor : PlayTarget.Both);
            if (handle is null) continue;

            handle.Seek(sound.At);
            if (sound.Paused) handle.Pause();

            moved.Add(new Moved(sound.From, handle));
        }

        lock (_gate)
        {
            _parked.Clear();
            _parked.AddRange(stillWaiting);
        }

        if (stillWaiting.Count > 0)
            Log.Info($"No output is running; holding {stillWaiting.Count} sound(s) until one is.");

        if (moved.Count > 0)
            Log.Info($"Outputs changed; moved {moved.Count} playing sound(s) onto them.");

        return moved;
    }

    /// <summary>A sound waiting for an output to play on, and where it had got to.</summary>
    internal sealed record Parked(PlaybackHandle From, string SoundId, double At, bool Paused, bool Preview, long Since);

    private readonly List<Parked> _parked = new();

    /// <summary>How long a sound is held for an output to come back before it is let go.</summary>
    private const int ParkedForMs = 120_000;

    /// <summary>
    /// Whether this sound stopped only because there was nothing to play it on, and will be
    /// picked up again when there is. To anything following a sound to see when it ends,
    /// that is not the end.
    /// </summary>
    public bool IsHeldForOutput(PlaybackHandle handle)
    {
        lock (_gate) return _parked.Any(w => ReferenceEquals(w.From, handle));
    }

    /// <summary>True when at least one output is open, so a sound has somewhere to go.</summary>
    public bool HasRunningOutput => VirtualMicBus.IsRunning || MonitorBus.IsRunning;

    /// <summary>Which devices the sound is actually going to, as opposed to what is asked for.</summary>
    private (bool, string?, int, bool, string?, int) Routing() =>
        (VirtualMicBus.IsRunning, VirtualMicBus.DeviceId, VirtualMicBus.Generation,
         MonitorBus.IsRunning, MonitorBus.DeviceId, MonitorBus.Generation);

    private bool AddVoice(PlaybackHandle handle, OutputBus bus, string path, VoiceSettings settings,
                          double knownSeconds)
    {
        if (bus.Format is not { } format) return false;

        try
        {
            VoiceBase voice;

            // A song is too long to hold decoded in memory, and the library already knows
            // how long it is. Asking the cache anyway opened the file just to read its
            // length and close it again — once for each output — before it was opened a
            // third and fourth time to actually play. A second of slack, because the
            // length in the tags and the length the decoder reports can differ slightly.
            var tooLong = knownSeconds > Cache.MaxCacheableSeconds + 1;

            var cached = tooLong ? Cache.TryGet(path) : Cache.GetOrLoad(path);
            if (cached is not null)
            {
                // Reuse the analysis we already did when decoding.
                if (settings.Normalize && settings.PeakAmplitude <= 0.0001f)
                    settings = With(settings, cached.Peak);

                voice = new CachedVoice(cached, settings, format);
            }
            else
            {
                voice = new StreamingVoice(path, settings, format);
            }

            handle.Attach(voice);
            bus.AddVoice(voice);
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not start '{Path.GetFileName(path)}' on {bus.Name}: {ex.Message}");
            return false;
        }
    }

    private static VoiceSettings With(VoiceSettings settings, float peak)
    {
        var copy = settings.Clone();
        copy.PeakAmplitude = peak;
        return copy;
    }

    public void StopAll(int fadeMs = -1)
    {
        // Stopping is somebody deciding what plays. Anything being held for an output to
        // come back is let go, so it does not start up again over the top of that.
        lock (_gate) _parked.Clear();

        if (fadeMs < 0) fadeMs = _settings.Settings.Playback.GlobalFadeOutMs;
        foreach (var handle in Active) handle.Stop(fadeMs);
    }

    public void StopSound(string soundId, int fadeMs = -1)
    {
        if (fadeMs < 0) fadeMs = _settings.Settings.Playback.GlobalFadeOutMs;
        foreach (var handle in Active.Where(h => h.SoundId == soundId)) handle.Stop(fadeMs);
    }

    public void PauseAll()
    {
        foreach (var handle in Active) handle.Pause();
        PlaybackChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ResumeAll()
    {
        foreach (var handle in Active) handle.Resume();
        PlaybackChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Pause everything if anything is running, otherwise resume.</summary>
    public void TogglePauseAll()
    {
        var handles = Active;
        if (handles.Count == 0) return;

        if (handles.Any(h => !h.IsPaused)) PauseAll();
        else ResumeAll();
    }

    public void SetSoundboardMuted(bool muted)
    {
        SoundboardMuted = muted;
        var gain = muted ? 0f : 1f;
        foreach (var handle in Active) handle.SetExternalGain(gain);
        PlaybackChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Everything currently going out to the virtual microphone — the soundboard *and* the
    /// user's own voice.
    ///
    /// This is deliberately a different thing from muting the microphone. Muting the mic
    /// stops your voice while the soundboard keeps playing into the call; this stops the
    /// whole feed, so the call hears nothing at all, while your own headphones carry on
    /// exactly as before. It is the "hold on a moment" control.
    /// </summary>
    public bool VirtualMicMuted
    {
        get => VirtualMicBus.Muted;
        private set => VirtualMicBus.Muted = value;
    }

    public void SetVirtualMicMuted(bool muted)
    {
        VirtualMicMuted = muted;
        PlaybackChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Master volume, 0..1, applied to both buses immediately.</summary>
    public void SetMasterVolume(float volume)
    {
        var audio = _settings.Settings.Audio;
        audio.MasterVolume = Math.Clamp(volume, 0f, 1f);
        VirtualMicBus.Volume = audio.VirtualMicVolume * audio.MasterVolume;
        MonitorBus.Volume = audio.MonitorVolume * audio.MasterVolume;
    }

    private void Fail(string message)
    {
        Log.Warn(message);
        PlaybackFailed?.Invoke(this, message);
    }

    private void Tick()
    {
        if (_disposed) return;

        // Voices that stopped without their mixer input being removed (device dropped
        // mid-playback) would otherwise linger forever.
        List<PlaybackHandle> stale;
        lock (_gate)
        {
            stale = _active.Where(h => h.IsCompleted).ToList();
            foreach (var h in stale) _active.Remove(h);
        }

        foreach (var h in stale) h.DisposeVoices();

        if (IsAnythingPlaying || stale.Count > 0)
            Tick10Hz?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Warm the cache for the sounds the user is most likely to hit next.</summary>
    public Task PreloadAsync(IEnumerable<SoundEntry> entries, CancellationToken ct = default)
    {
        var perf = _settings.Settings.Performance;
        if (!perf.PreloadFrequentSounds) return Task.CompletedTask;

        var paths = entries
            .Where(e => !e.IsMissing && !e.IsBroken)
            .OrderByDescending(e => e.IsFavorite)
            .ThenByDescending(e => e.PlayCount)
            .Take(Math.Max(1, perf.PreloadCount))
            .Select(e => e.FilePath);

        return Cache.PreloadAsync(paths, ct);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _tick.Dispose();
        StopAll(0);

        foreach (var handle in Active) handle.DisposeVoices();
        lock (_gate) _active.Clear();

        VirtualMicBus.Dispose();
        MonitorBus.Dispose();
        Cache.Clear();
    }
}
