using System.Diagnostics;
using ProjectSoundboard.Audio;
using ProjectSoundboard.Core.Models;
using ProjectSoundboard.Core.Storage;

namespace PlayProbe;

/// <summary>
/// How long the thread that asks for a sound waits before it gets control back.
///
/// In the app that thread is the interface: a click or a hotkey calls Play and nothing else
/// happens on screen until it returns. For a song — too long to be held decoded in memory —
/// what it waits for is the file being opened, so this counts how long that takes, both
/// outputs running, the way it is when a virtual cable is in use.
/// </summary>
internal static class Program
{
    /// <summary>
    /// A short sound is held decoded in memory. Saved over with different audio — trimmed
    /// in an editor, say — it has to be decoded again, not played from what was held.
    /// </summary>
    private static int Edited(string first, string second)
    {
        var path = Path.Combine(Path.GetTempPath(), "psb-play-probe-edited.wav");
        File.Copy(first, path, true);

        var cache = new ProjectSoundboard.Audio.Playback.SoundCache();

        var before = cache.GetOrLoad(path);
        var again = cache.GetOrLoad(path);

        File.Copy(second, path, true);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(5));

        var after = cache.GetOrLoad(path);
        File.Delete(path);

        Console.WriteLine($"  as first saved  : {before?.DurationSeconds:0.0} s");
        Console.WriteLine($"  asked again     : {(ReferenceEquals(before, again) ? "from memory" : "decoded again")}");
        Console.WriteLine($"  after the edit  : {after?.DurationSeconds:0.0} s");

        if (before is null || after is null) { Console.WriteLine("FAIL - could not be decoded."); return 1; }
        if (!ReferenceEquals(before, again)) { Console.WriteLine("FAIL - an unchanged file was decoded twice."); return 1; }
        if (Math.Abs(before.DurationSeconds - after.DurationSeconds) < 1) { Console.WriteLine("FAIL - the old audio was played after the file changed."); return 1; }

        Console.WriteLine("PASS - an edited sound is read again, an untouched one is not.");
        return 0;
    }

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length == 3 && args[0] == "--edited") return Edited(args[1], args[2]);

        var from = args.FirstOrDefault() ?? @"C:\Users\Ranger\Music\Project Soundboard";

        var sample = File.Exists(from)
            ? from
            : Directory.EnumerateFiles(from, "*.mp3").OrderByDescending(f => new FileInfo(f).Length).First();

        var settings = new SettingsService();
        settings.Load();

        var audio = settings.Settings.Audio;
        audio.MasterVolume = 0.02f;
        audio.MonitorEnabled = true;
        audio.MonitorDeviceId = null;

        using var devices = new AudioDeviceService();

        // Two different devices, as with a cable: the sound is opened once for each.
        var second = devices.GetDevices(DeviceKind.Output).FirstOrDefault(d => d.IsVirtualCable)
                     ?? devices.GetDevices(DeviceKind.Output).FirstOrDefault(d => !d.IsDefault);

        audio.VirtualMicEnabled = second is not null;
        audio.VirtualMicDeviceId = second?.Id;

        using var engine = new AudioEngine(settings, devices);
        engine.ApplyAudioSettings();

        // What the library knows about the file without opening it.
        var entry = new SoundEntry { FilePath = sample };
        ProjectSoundboard.Core.Library.AudioFileMetadataReader.Populate(entry);

        Console.WriteLine($"  song    : {Path.GetFileName(sample)} ({entry.DurationSeconds:0} s)");
        Console.WriteLine($"  outputs : {(engine.VirtualMicBus.IsRunning ? 2 : 1)}");

        var times = new List<double>();

        for (var i = 0; i < 7; i++)
        {
            var clock = Stopwatch.StartNew();
            var handle = engine.Play(entry);
            times.Add(clock.Elapsed.TotalMilliseconds);

            if (handle is null) { Console.WriteLine("FAIL - nothing played."); return 1; }

            Thread.Sleep(400);
            engine.StopAll(0);
            Thread.Sleep(250);
        }

        times.Sort();
        Console.WriteLine($"  Play() returns after : median {times[times.Count / 2]:0.0} ms, worst {times[^1]:0.0} ms, best {times[0]:0.0} ms");
        return 0;
    }
}
