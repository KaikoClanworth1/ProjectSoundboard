using System.Reflection;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using ProjectSoundboard.Audio;
using ProjectSoundboard.Core.Models;
using ProjectSoundboard.Core.Storage;

namespace SupervisorProbe;

/// <summary>
/// What the app does when an output device stops working underneath it.
///
/// The report was that the right headset is shown as selected and nothing plays through it
/// until another device is chosen and then the headset again. The logs behind that report
/// say why: the device failed to open as the app started, or dropped out later, and nothing
/// ever tried it a second time.
///
/// A headset cannot be unplugged from a test, so the failures are produced the way they
/// arrive: the device is stopped behind the app's back, paused so it stops taking audio
/// without saying so, or named in the settings while Windows has it down as unplugged. Each
/// time the question is the same — does the sound come back by itself, on the right device,
/// from where it had got to.
/// </summary>
internal static class Program
{
    private static int _failures;

    [STAThread]
    private static int Main(string[] args)
    {
        var from = args.FirstOrDefault() ?? @"C:\Users\Ranger\Music\Project Soundboard";

        var sample = File.Exists(from)
            ? from
            : Directory.Exists(from)
                ? Directory.EnumerateFiles(from, "*.mp3").OrderByDescending(f => new FileInfo(f).Length).FirstOrDefault()
                : null;

        if (sample is null) { Console.WriteLine("No sample audio."); return 1; }

        var settings = new SettingsService();
        settings.Load();

        var audio = settings.Settings.Audio;
        audio.VirtualMicEnabled = false;      // one output keeps what is being measured plain
        audio.MonitorEnabled = true;
        audio.MonitorDeviceId = null;         // whatever Windows calls the default
        audio.MasterVolume = 0.05f;           // somebody is probably wearing the headset
        settings.Settings.Microphone.PassthroughEnabled = false;

        using var devices = new AudioDeviceService();
        using var engine = new AudioEngine(settings, devices);
        using var microphone = new MicPassthrough(settings, devices, engine);
        using var supervisor = new AudioSupervisor(engine, microphone, devices);

        var entry = new SoundEntry { FilePath = sample };
        SoundEntry? Find(string id) => id == entry.Id ? entry : null;

        // What the app does once a second: look, and reopen through the same call that
        // carries playing sounds across.
        AudioHealth Look() => supervisor.Check(() => engine.Reroute(engine.ApplyAudioSettings, Find));

        // Wait for the supervisor to say it has put things right, looking as often as the
        // app does when it has been told something happened.
        (bool Recovered, long Ms) WaitForRecovery(int timeoutMs)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();

            while (clock.ElapsedMilliseconds < timeoutMs)
            {
                if (Look() == AudioHealth.Recovered) return (true, clock.ElapsedMilliseconds);
                Thread.Sleep(200);
            }

            return (false, clock.ElapsedMilliseconds);
        }

        engine.ApplyAudioSettings();

        if (!engine.MonitorBus.IsRunning)
        {
            Console.WriteLine($"The default output would not open: {engine.MonitorBus.LastError}");
            return 1;
        }

        Console.WriteLine($"  output : {engine.MonitorBus.DeviceName}");
        Console.WriteLine($"  song   : {Path.GetFileName(sample)}");
        Console.WriteLine();

        Check("nothing is wrong to begin with", Look() == AudioHealth.Healthy);

        // ---- 1. the device stops, mid-song ------------------------------------------
        Console.WriteLine();
        Console.WriteLine("1. the device stops while a song is playing");

        var first = engine.Play(entry);
        if (first is null) { Console.WriteLine("FAIL - nothing played."); return 1; }

        Thread.Sleep(2500);
        var reached = first.FurthestPositionSeconds;

        var noticed = 0;
        supervisor.LookNow += (_, _) => Interlocked.Increment(ref noticed);

        Output(engine.MonitorBus)!.Stop();          // what a headset switching off looks like
        Thread.Sleep(150);

        Check("the bus knows it is no longer running", !engine.MonitorBus.IsRunning);
        Check("and said so at once, rather than waiting to be asked", Volatile.Read(ref noticed) > 0);

        var (back, took) = WaitForRecovery(6000);
        Check($"it reopened by itself ({took} ms)", back && engine.MonitorBus.IsRunning);

        Thread.Sleep(600);

        var now = engine.Active.FirstOrDefault(h => h.SoundId == entry.Id && !h.IsCompleted);
        var position = now?.FurthestPositionSeconds ?? -1;

        Console.WriteLine($"     had reached {reached:0.00}s, now at {position:0.00}s");

        Check("the song is playing again", now is not null);
        Check("from where it had got to, not from the start", position >= reached - 0.3 && position <= reached + 3);
        Check("as one copy, with the dead one gone", engine.Active.Count(h => !h.IsCompleted) == 1 && first.IsCompleted);
        Check("and audibly", Audible(engine.MonitorBus));

        // ---- 2. the device goes quiet without saying anything ---------------------------
        Console.WriteLine();
        Console.WriteLine("2. the device stops taking audio but reports nothing");

        var generation = engine.MonitorBus.Generation;
        Output(engine.MonitorBus)!.Pause();          // still "running", no longer asking for audio

        Check("it still claims to be running", engine.MonitorBus.IsRunning);

        var (woke, wokeAfter) = WaitForRecovery(12000);
        Check($"it was noticed and reopened ({wokeAfter} ms)", woke && engine.MonitorBus.Generation > generation);

        Thread.Sleep(600);
        Check("and the song is audible again", Audible(engine.MonitorBus));

        engine.StopAll(0);
        Thread.Sleep(300);

        // ---- 3. the chosen device is one Windows has down as unplugged --------------------
        Console.WriteLine();
        Console.WriteLine("3. the chosen device is not connected when the app starts");

        using var enumerator = new MMDeviceEnumerator();

        var away = enumerator
            .EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Unplugged | DeviceState.NotPresent | DeviceState.Disabled)
            .FirstOrDefault();

        var fallback = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia).ID;

        if (away is null)
        {
            Console.WriteLine("     (this machine has no disconnected output to try it with)");
        }
        else
        {
            string name;
            try { name = away.FriendlyName; } catch { name = away.ID; }
            Console.WriteLine($"     chosen: {name} ({away.State})");

            engine.MonitorBus.Stop();
            audio.MonitorDeviceId = away.ID;
            engine.ApplyAudioSettings();

            Check("sound still has somewhere to go", engine.MonitorBus.IsRunning);
            Check("which is the default device, standing in", engine.MonitorBus.DeviceId == fallback);
            Check("the choice itself is kept for when it comes back", audio.MonitorDeviceId == away.ID);
            Check("the app can tell it is away", !devices.IsAvailable(away.ID) && devices.NameOf(away.ID) is not null);

            Look();
            Check("and it is not reopened over and over while it is away", Look() == AudioHealth.Healthy);
        }

        // ---- 4. a device nobody has heard of ------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("4. the chosen device no longer exists at all");

        engine.MonitorBus.Stop();
        audio.MonitorDeviceId = "{0.0.0.00000000}.{00000000-0000-0000-0000-000000000000}";
        engine.ApplyAudioSettings();

        Check("sound still has somewhere to go", engine.MonitorBus.IsRunning && engine.MonitorBus.DeviceId == fallback);

        // ---- 5. the chosen device comes back -------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("5. the chosen device becomes available while a stand-in is in use");

        var other = enumerator
            .EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)
            .FirstOrDefault(d => d.ID != fallback);

        if (other is null)
        {
            Console.WriteLine("     (this machine has only one output, so there is nothing to come back to)");
        }
        else
        {
            var playing = engine.Play(entry);
            Thread.Sleep(1500);
            var before = playing?.FurthestPositionSeconds ?? 0;

            // The same thing as it arriving: the id the settings ask for is now one that works.
            audio.MonitorDeviceId = other.ID;

            var (moved, movedAfter) = WaitForRecovery(6000);

            Check($"the output moved to it ({movedAfter} ms)", moved && engine.MonitorBus.DeviceId == other.ID);

            Thread.Sleep(500);
            var carried = engine.Active.FirstOrDefault(h => !h.IsCompleted)?.FurthestPositionSeconds ?? -1;

            Console.WriteLine($"     had reached {before:0.00}s, now at {carried:0.00}s on {engine.MonitorBus.DeviceName}");
            Check("and the song went with it", carried >= before - 0.3 && carried <= before + 3);

            engine.StopAll(0);
        }

        // ---- the reopening itself fails -----------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("   a song is playing and, for a while, there is nothing to play it on");

        audio.MonitorDeviceId = null;
        engine.ApplyAudioSettings();

        var held = engine.Play(entry)!;
        Thread.Sleep(1500);
        var heldAt = held.FurthestPositionSeconds;

        // Every output gone at once: what one failed attempt at reopening leaves behind.
        var lost = engine.Reroute(() => { audio.MonitorEnabled = false; engine.ApplyAudioSettings(); }, Find);

        Check("nothing is playing, because nothing can", lost.Count == 0 && !engine.HasRunningOutput);
        Check("but the song is held, not thrown away", engine.IsHeldForOutput(held));
        Check("and is not left in the list as still playing", engine.Active.All(h => h.IsCompleted) || engine.Active.Count == 0);

        Thread.Sleep(700);

        var resumed = engine.Reroute(() => { audio.MonitorEnabled = true; engine.ApplyAudioSettings(); }, Find);
        Thread.Sleep(400);

        var resumedAt = resumed.Count == 1 ? resumed[0].To.FurthestPositionSeconds : -1;
        Console.WriteLine($"     had reached {heldAt:0.00}s, picked up at {resumedAt:0.00}s");

        Check("when an output is back, it carries on", resumed.Count == 1 && ReferenceEquals(resumed[0].From, held));
        Check("from where it stopped, not from where the clock has got to", resumedAt >= heldAt - 0.3 && resumedAt <= heldAt + 1.5);
        Check("and is no longer being held", !engine.IsHeldForOutput(held));

        engine.StopAll(0);
        Thread.Sleep(300);

        // ---- 6. nothing to be done ------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("6. an output that is switched off is left off");

        audio.MonitorEnabled = false;
        Look();
        Thread.Sleep(200);

        Check("it is stopped", !engine.MonitorBus.IsRunning);
        Check("and that is not treated as a fault", Look() == AudioHealth.Healthy);

        Console.WriteLine();
        Console.WriteLine(_failures == 0
            ? "PASS - an output that drops out comes back by itself, with what was playing."
            : $"{_failures} FAILED");

        return _failures == 0 ? 0 : 1;
    }

    private static void Check(string what, bool ok)
    {
        Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {what}");
        if (!ok) _failures++;
    }

    /// <summary>The device itself, which the bus quite rightly keeps to itself.</summary>
    private static WasapiOut? Output(OutputBus bus) =>
        (WasapiOut?)typeof(OutputBus).GetField("_output", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(bus);

    /// <summary>Whether anything has come out of the bus in the last half second or so.</summary>
    private static bool Audible(OutputBus bus)
    {
        var peak = 0f;

        for (var i = 0; i < 12; i++)
        {
            Thread.Sleep(50);
            if (bus.Meter is { } meter) peak = Math.Max(peak, meter.Peak);
        }

        return peak > 0.001f;
    }
}
