using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using NAudio.Wave;
using ProjectSoundboard.App.Services;
using ProjectSoundboard.App.ViewModels;
using ProjectSoundboard.Audio;

namespace WatchProbe;

/// <summary>
/// The same failure as SupervisorProbe, one layer up: through the app's own services and
/// the main window's view model, on a real dispatcher, with nothing calling the supervisor
/// except the timer the app itself sets up.
///
/// SupervisorProbe shows the audio layer can recover. This shows the app actually asks it
/// to — that the once-a-second look is wired up, runs where it should, and says what it did.
/// It builds the view model without the window, so it can run beside a copy of the app that
/// is already open.
/// </summary>
internal static class Program
{
    /// <summary>
    /// How long the parts of starting up take, with whatever settings and library have been
    /// put in this probe's own Data folder. Run it with a copy of a real one: an empty
    /// library starts instantly whatever the code does.
    /// </summary>
    private static int Startup()
    {
        _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var services = AppServices.Initialise();
        var loaded = clock.Elapsed.TotalMilliseconds;

        clock.Restart();
        using var viewModel = new MainViewModel(services);
        var built = clock.Elapsed.TotalMilliseconds;

        Console.WriteLine($"  library              : {services.Library.Count} sounds");
        Console.WriteLine($"  services             : {loaded:0} ms");
        Console.WriteLine($"  main view model      : {built:0} ms");

        services.Dispose();
        return 0;
    }

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--startup") return Startup();

        var failures = 0;
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };

        var services = AppServices.Initialise();

        var audio = services.Settings.Settings.Audio;
        audio.VirtualMicEnabled = false;
        audio.MonitorEnabled = true;
        audio.MonitorDeviceId = null;
        audio.MasterVolume = 0.05f;
        services.Settings.Settings.Microphone.PassthroughEnabled = false;
        services.Settings.Settings.Library.ScanOnStartup = false;

        services.StartAudio();

        var bus = services.Engine.MonitorBus;
        if (!bus.IsRunning) { Console.WriteLine($"The default output would not open: {bus.LastError}"); return 1; }

        using var viewModel = new MainViewModel(services);

        Console.WriteLine($"  output : {bus.DeviceName}");

        var generation = bus.Generation;
        string? saidAfterwards = null;

        void After(double seconds, Action action)
        {
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(seconds) };
            timer.Tick += (_, _) => { timer.Stop(); action(); };
            timer.Start();
        }

        // Let it settle, then take the device away the way a headset switching off does.
        After(1.5, () =>
        {
            viewModel.StatusMessage = string.Empty;

            var output = (WasapiOut?)typeof(OutputBus)
                .GetField("_output", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(bus);

            output!.Stop();
            Console.WriteLine("  device stopped behind the app's back");
        });

        // Nothing here touches the supervisor. If the bus is back, the app did it.
        After(5.0, () =>
        {
            saidAfterwards = viewModel.StatusMessage;
            app.Shutdown();
        });

        app.Run();

        Console.WriteLine($"  running again        : {bus.IsRunning}");
        Console.WriteLine($"  reopened (run {generation} -> {bus.Generation})");
        Console.WriteLine($"  what the app said    : {saidAfterwards}");

        if (!bus.IsRunning) { Console.WriteLine("FAIL - the app left the output dead."); failures++; }
        if (bus.Generation <= generation) { Console.WriteLine("FAIL - the output was never reopened."); failures++; }

        if (string.IsNullOrWhiteSpace(saidAfterwards) || !saidAfterwards.Contains(bus.DeviceName ?? "?"))
        {
            Console.WriteLine("FAIL - nothing told the user what happened.");
            failures++;
        }

        services.Dispose();

        Console.WriteLine();
        Console.WriteLine(failures == 0
            ? "PASS - the running app notices a dead output and reopens it on its own."
            : $"{failures} FAILED");

        return failures == 0 ? 0 : 1;
    }
}
