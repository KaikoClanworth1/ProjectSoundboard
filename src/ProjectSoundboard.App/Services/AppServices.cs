using ProjectSoundboard.Audio;
using ProjectSoundboard.Core.Library;
using ProjectSoundboard.Core.Storage;

namespace ProjectSoundboard.App.Services;

/// <summary>
/// Composition root. A desktop app with one of each service does not need a container;
/// what it does need is one obvious place where construction order is written down.
/// </summary>
public sealed class AppServices : IDisposable
{
    private static AppServices? _instance;

    /// <summary>The single instance, created by <see cref="App.OnStartup"/>.</summary>
    public static AppServices Current =>
        _instance ?? throw new InvalidOperationException("Services have not been initialised yet.");

    public static bool IsInitialised => _instance is not null;

    public SettingsService Settings { get; }
    public PresetService Presets { get; }
    public LibraryService Library { get; }
    public SearchService Search { get; }
    public ImportService Import { get; }
    public BackupService Backup { get; }

    public AudioDeviceService Devices { get; }
    public AudioEngine Engine { get; }
    public MicPassthrough Microphone { get; }

    /// <summary>Notices when a device drops out or comes back, and says when to reopen.</summary>
    public AudioSupervisor Supervisor { get; }

    public ThemeService Theme { get; }
    public HotkeyService Hotkeys { get; }
    public ImageCacheService Images { get; }
    public UpdateService Updates { get; }
    public StreamOverlayServer Overlay { get; }

    private AppServices()
    {
        AppPaths.EnsureCreated();
        Log.Start();

        Settings = new SettingsService();
        Settings.Load();

        Presets = new PresetService(Settings);

        Library = new LibraryService(Settings);
        Library.Load();

        Search = new SearchService(Settings, Library);
        Import = new ImportService(Settings, Library);
        Backup = new BackupService(Settings, Library);

        Devices = new AudioDeviceService();
        Engine = new AudioEngine(Settings, Devices);
        Microphone = new MicPassthrough(Settings, Devices, Engine);
        Supervisor = new AudioSupervisor(Engine, Microphone, Devices);

        Theme = new ThemeService(Settings);
        Hotkeys = new HotkeyService(Settings);
        Updates = new UpdateService(Settings);

        // Only listens if the user switched it on; Apply is a no-op otherwise.
        Overlay = new StreamOverlayServer(Settings, Library, Engine);
        Overlay.Apply();

        // If we just came back from an update, the staged copy has served its purpose.
        UpdateService.CleanUpStaging();
        Images = new ImageCacheService
        {
            BudgetBytes = Math.Max(32, Settings.Settings.Performance.ImageCacheMb) * 1024L * 1024L,
            Enabled = Settings.Settings.Performance.CacheImages
        };
    }

    public static AppServices Initialise() => _instance ??= new AppServices();

    /// <summary>
    /// The setup, for a crash report. Devices and library size are what usually differ
    /// between a machine where something happens and one where it does not, and asking for
    /// them after the fact never gets a complete answer.
    /// </summary>
    public string DescribeForCrashReport()
    {
        var text = new System.Text.StringBuilder();

        try
        {
            var audio = Settings.Settings.Audio;
            var mic = Settings.Settings.Microphone;

            text.AppendLine($"Sounds        : {Library.Sounds.Count} in {Library.Groups.Count} group(s), " +
                            $"{Settings.Settings.Library.Folders.Count} folder(s)");
            text.AppendLine($"Virtual mic   : {Describe(Engine.VirtualMicBus.DeviceName, Engine.VirtualMicBus.IsRunning, audio.VirtualMicEnabled)}");
            text.AppendLine($"Monitor       : {Describe(Engine.MonitorBus.DeviceName, Engine.MonitorBus.IsRunning, audio.MonitorEnabled)}");
            text.AppendLine($"Microphone    : {Describe(Microphone.DeviceName, Microphone.IsRunning, mic.PassthroughEnabled)}");
            text.AppendLine($"Format        : {audio.SampleRate} Hz, {audio.Channels} ch, " +
                            $"{audio.BufferSizeMs} ms buffer, low latency {audio.LowLatencyMode}");
            text.AppendLine($"Playing       : {Engine.Active.Count} sound(s)");
            text.AppendLine($"View          : {Settings.Settings.Appearance.ViewMode}, " +
                            $"theme {Settings.Settings.Appearance.Theme}");

            // These decide whether closing the window closes the app, so they are the first
            // thing worth knowing when somebody reports it lingering in the background.
            var general = Settings.Settings.General;
            text.AppendLine($"Window        : close to tray {general.CloseToTray}, " +
                            $"minimise to tray {general.MinimizeToTray}, " +
                            $"start minimised {general.StartMinimized}");
            text.AppendLine($"Hotkeys       : {Settings.Settings.Hotkeys.Count} bound, " +
                            $"{Hotkeys.Conflicts.Count} in conflict, {Hotkeys.Disabled.Count} switched off");
            text.AppendLine($"OBS overlay   : {(Overlay.IsRunning ? Overlay.Url : Settings.Settings.Overlay.Enabled ? $"not running ({Overlay.LastError})" : "switched off")}");

            if (Engine.VirtualMicBus.LastError is { } e1) text.AppendLine($"Virtual mic error : {e1}");
            if (Engine.MonitorBus.LastError is { } e2) text.AppendLine($"Monitor error     : {e2}");
            if (Microphone.LastError is { } e3) text.AppendLine($"Microphone error  : {e3}");
        }
        catch (Exception ex)
        {
            text.AppendLine($"(could not be collected in full: {ex.Message})");
        }

        return text.ToString().TrimEnd();

        static string Describe(string? device, bool running, bool enabled) =>
            !enabled ? "switched off"
            : device is null ? "no device"
            : $"{device}{(running ? "" : " (not running)")}";
    }

    /// <summary>
    /// Bring the audio stack up from the current settings. Called at startup and whenever
    /// the user changes a device.
    /// </summary>
    public void StartAudio()
    {
        Engine.ApplyAudioSettings();

        // Both ways round. Only ever starting it meant a preset could turn passthrough on but
        // never off: switching to one with the microphone out of the mix left the microphone
        // exactly where it was, still running on the device the last preset chose, and the
        // only way to actually change it was by hand — which is the thing presets are for.
        if (Settings.Settings.Microphone.PassthroughEnabled) Microphone.Start();
        else Microphone.Stop();
    }

    /// <summary>
    /// Bring the audio stack back in line with the settings after a device dropped out or
    /// came back, touching only what is actually wrong.
    ///
    /// The difference from <see cref="StartAudio"/> is the microphone. That restarts it
    /// every time, because it is called when somebody changed a setting and the microphone
    /// may be one of the things they changed. This runs on its own, unasked, and restarting
    /// a microphone that was fine because a headset blinked would put a gap in somebody's
    /// voice for no reason.
    /// </summary>
    public void HealAudio()
    {
        Engine.ApplyAudioSettings();

        if (!Microphone.NeedsAttention()) return;

        if (Settings.Settings.Microphone.PassthroughEnabled) Microphone.Start();
        else Microphone.Stop();
    }

    public void Dispose()
    {
        // Saving comes first, before anything that can block. Stopping a WASAPI device waits
        // on its driver for as long as that driver takes, and the shutdown watchdog will end
        // the process if that runs on — which must never be able to happen with the library
        // half written. Nothing here needs the audio stack to still be up.
        Step("saving", () =>
        {
            Library.SaveIfDirty();
            Library.Dispose();
            Settings.Save();
        });

        // Named and timed. When shutting down overruns, which device it was is the question.
        Step("stream overlay", () => Overlay.Dispose());
        Step("hotkeys", () => Hotkeys.Dispose());
        Step("audio supervisor", () => Supervisor.Dispose());
        Step("microphone", () => Microphone.Dispose());
        Step("audio outputs", () => Engine.Dispose());
        Step("audio devices", () => Devices.Dispose());

        Log.Info("Project Soundboard closed.");
        Log.Shutdown();

        _instance = null;
    }

    private static void Step(string name, Action action)
    {
        ShutdownWatchdog.Reached(name);

        var clock = System.Diagnostics.Stopwatch.StartNew();

        try { action(); }
        catch (Exception ex) { Log.Warn($"Shutting down '{name}' failed: {ex.Message}"); }

        // Everything here should be effectively instant, so anything slow is worth knowing
        // about even when it does eventually finish.
        if (clock.ElapsedMilliseconds > 400)
            Log.Warn($"Shutting down '{name}' took {clock.ElapsedMilliseconds} ms.");
    }
}
