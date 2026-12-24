using System.Diagnostics;
using ProjectSoundboard.Core.Library;
using ProjectSoundboard.Core.Storage;

namespace SaveProbe;

/// <summary>
/// What saving the library costs the thread that asks for it.
///
/// The interface asks twenty times a second whether the library needs saving. It used to be
/// answered by saving it there and then, all of it, on the interface thread, the moment
/// anything had changed — and playing a sound changes it. This measures what that cost and
/// checks what replaced it: the asking is free, a burst of changes is written once, a few
/// seconds later, and shutting down still leaves nothing unwritten.
/// </summary>
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        var count = args.Length > 0 && int.TryParse(args[0], out var n) ? n : 1100;
        var failures = 0;

        var folder = Path.Combine(Path.GetTempPath(), "psb-save-probe");
        if (Directory.Exists(folder)) Directory.Delete(folder, true);
        Directory.CreateDirectory(folder);

        // Real files, so the scan indexes them; empty ones are enough for an index.
        for (var i = 0; i < count; i++)
            File.WriteAllBytes(Path.Combine(folder, $"Some Artist - A Reasonably Long Song Title {i:00000}.mp3"), []);

        var settings = new SettingsService();
        settings.Load();
        settings.Settings.Library.Folders.Clear();
        settings.Settings.Library.Folders.Add(new() { Path = folder, Recursive = true, Watch = false });

        var library = new LibraryService(settings);
        library.Load();
        library.RemoveFromLibrary(library.Sounds.ToList());
        await library.ScanAsync();

        var sounds = library.Sounds;
        Console.WriteLine($"  library            : {sounds.Count} sounds, {new FileInfo(AppPaths.LibraryFile).Length / 1024:N0} KB on disk");

        // ---- what it used to cost, every time a sound was played ---------------------
        library.RecordPlayed(sounds[0]);

        var clock = Stopwatch.StartNew();
        library.SaveIfDirty();
        var whole = clock.Elapsed.TotalMilliseconds;

        Console.WriteLine($"  a full save        : {whole:0.0} ms   (what the interface used to wait for on every play)");

        // ---- what asking costs now --------------------------------------------------
        library.SaveIfDirty();
        var writtenBefore = File.GetLastWriteTimeUtc(AppPaths.LibraryFile);

        // A slider being dragged for two seconds, asked about at the interface's rate.
        var worst = 0.0;
        var asked = 0;
        clock.Restart();

        while (clock.ElapsedMilliseconds < 2000)
        {
            library.MarkMetadataDirty();

            var one = Stopwatch.GetTimestamp();
            library.SaveIfDue();
            worst = Math.Max(worst, Stopwatch.GetElapsedTime(one).TotalMilliseconds);

            asked++;
            Thread.Sleep(50);
        }

        var duringDrag = File.GetLastWriteTimeUtc(AppPaths.LibraryFile) != writtenBefore;

        Console.WriteLine($"  asked {asked} times     : worst {worst:0.000} ms each");

        if (worst > 2.0) { Console.WriteLine("FAIL - asking whether to save made the caller wait."); failures++; }
        if (duringDrag) { Console.WriteLine("FAIL - it saved in the middle of the changes instead of after them."); failures++; }

        // ---- and it does get written -------------------------------------------------
        clock.Restart();
        var written = false;

        while (clock.ElapsedMilliseconds < 6000 && !written)
        {
            library.SaveIfDue();
            Thread.Sleep(50);
            written = File.GetLastWriteTimeUtc(AppPaths.LibraryFile) != writtenBefore;
        }

        Console.WriteLine($"  written afterwards : {written} ({clock.ElapsedMilliseconds + 2000} ms after the first change)");
        if (!written) { Console.WriteLine("FAIL - the changes were never written."); failures++; }

        // ---- shutting down straight after a change loses nothing -------------------------
        var target = library.Sounds[^1];
        target.CustomName = "Changed Just Before Closing";
        library.MarkMetadataDirty();
        library.SaveIfDue();          // noticed, not yet due
        library.Dispose();

        var reloaded = new LibraryService(settings);
        reloaded.Load();

        var kept = reloaded.GetById(target.Id)?.CustomName == "Changed Just Before Closing";
        Console.WriteLine($"  kept on closing    : {kept}");
        if (!kept) { Console.WriteLine("FAIL - a change made just before closing was lost."); failures++; }

        try { Directory.Delete(folder, true); } catch { /* a temp folder left behind is not a failure */ }

        Console.WriteLine();
        Console.WriteLine(failures == 0
            ? "PASS - saving no longer makes the interface wait, and nothing is lost."
            : $"{failures} FAILED");

        return failures == 0 ? 0 : 1;
    }
}
