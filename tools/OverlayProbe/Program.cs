using System.IO;
using System.Net.Http;
using ProjectSoundboard.App.Services;
using ProjectSoundboard.Audio;
using ProjectSoundboard.Core.Library;
using ProjectSoundboard.Core.Models;
using ProjectSoundboard.Core.Storage;

namespace OverlayProbe;

/// <summary>
/// Runs the OBS overlay server against a throwaway library, so the page can be looked at in
/// a browser without the app, a sound card or anything actually playing.
///
///   OverlayProbe [port] [seconds] [image]
///
/// Builds three sounds — one with artwork, one with an emoji, one with neither — and keeps a
/// test card of one of them on screen. Write 0, 1 or 2 to control.txt in the data folder it
/// prints to switch between them, or "none" to let the card go.
/// </summary>
internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "ui") return SettingsShot.Run(args.Length > 1 ? args[1] : "settings.png");
        return Serve(args).GetAwaiter().GetResult();
    }

    private static async Task<int> Serve(string[] args)
    {
        var port = args.Length > 0 ? int.Parse(args[0]) : 7599;
        var seconds = args.Length > 1 ? int.Parse(args[1]) : 60;
        var image = args.Length > 2 ? args[2] : null;

        var root = Path.Combine(Path.GetTempPath(), "OverlayProbe");
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        Directory.CreateDirectory(root);

        AppPaths.SetDataRoot(Path.Combine(root, "Data"));
        AppPaths.EnsureCreated();

        var settings = new SettingsService();
        settings.Load();
        settings.Settings.Overlay.Enabled = true;
        settings.Settings.Overlay.Port = port;

        var library = new LibraryService(settings);
        library.Load();

        var sounds = Path.Combine(root, "Sounds");
        Directory.CreateDirectory(sounds);

        string[] names = ["Daft Punk - Harder Better Faster Stronger", "Airhorn", "Wilhelm Scream"];
        var files = names.Select(n => WriteSilence(Path.Combine(sounds, n + ".wav"), 7)).ToList();

        var entries = library.AddFiles(files).OrderBy(e => Array.IndexOf(names, e.DisplayName)).ToList();
        var group = library.CreateGroup("Memes");
        library.AssignGroup(entries.Skip(1), group.Id);

        if (image is not null && File.Exists(image)) ImageStore.Store(entries[0], image);
        entries[1].Emoji = "📯";

        using var devices = new AudioDeviceService();
        using var engine = new AudioEngine(settings, devices);
        using var server = new StreamOverlayServer(settings, library, engine);

        server.Apply();
        if (!server.IsRunning)
        {
            Console.WriteLine($"FAIL — server did not start: {server.LastError}");
            return 1;
        }

        Console.WriteLine($"Serving {server.Url}  (data in {AppPaths.DataRoot})");

        // The routes answer, and the art route refuses anything that is not a sound id.
        using (var http = new HttpClient())
        {
            var page = await http.GetStringAsync(server.Url);
            var state = await http.GetStringAsync(server.Url + "api/state");
            var bogus = await http.GetAsync(server.Url + "art/..%2F..%2Fsettings.json");
            Console.WriteLine($"page {page.Length} chars, state {state}, bogus art {(int)bogus.StatusCode}");
        }

        var control = Path.Combine(AppPaths.DataRoot, "control.txt");
        File.WriteAllText(control, "0");

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var lastShown = TimeSpan.MinValue;
        var current = "";

        while (clock.Elapsed < TimeSpan.FromSeconds(seconds))
        {
            var wanted = File.Exists(control) ? File.ReadAllText(control).Trim() : "0";

            if (int.TryParse(wanted, out var index) && index >= 0 && index < entries.Count)
            {
                // A test card lasts eight seconds; renew it so a slow screenshot still finds one.
                if (wanted != current || clock.Elapsed - lastShown > TimeSpan.FromSeconds(6))
                {
                    server.ShowTestCard(entries[index]);
                    lastShown = clock.Elapsed;
                    current = wanted;
                }
            }
            else
            {
                current = wanted;
            }

            await Task.Delay(200);
        }

        Console.WriteLine("PASS");
        return 0;
    }

    private static string WriteSilence(string path, int seconds)
    {
        const int rate = 44100;
        var samples = rate * seconds;

        using var w = new BinaryWriter(File.Create(path));
        w.Write("RIFF"u8); w.Write(36 + samples * 2); w.Write("WAVE"u8);
        w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1);
        w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16);
        w.Write("data"u8); w.Write(samples * 2);
        w.Write(new byte[samples * 2]);
        return path;
    }
}
