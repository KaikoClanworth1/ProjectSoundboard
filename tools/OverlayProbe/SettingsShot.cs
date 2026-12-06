using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ProjectSoundboard.App.ViewModels;
using ProjectSoundboard.App.Views;
using ProjectSoundboard.Core.Models;

namespace OverlayProbe;

/// <summary>
/// Draws Settings â†’ Stream overlay to a PNG with the app's real styles, against a stand-in
/// view model â€” enough to prove the page loads and lays out without starting the whole app.
/// </summary>
internal static class SettingsShot
{
    public sealed class Stub
    {
        public SettingsSection Section { get; set; } = Environment.GetEnvironmentVariable("SECTION") is { } s ? Enum.Parse<SettingsSection>(s) : SettingsSection.StreamOverlay;
        public bool OverlayEnabled { get; set; } = true;
        public int OverlayPort { get; set; } = 7591;
        public OverlayTheme OverlayTheme { get; set; } = OverlayTheme.Dark;
        public OverlayCover OverlayCover { get; set; } = OverlayCover.Square;
        public bool OverlayMagicColors { get; set; } = true;
        public string OverlayTintColor { get; set; } = "#1DB954";
        public bool OverlayCoverGlow { get; set; } = true;
        public bool OverlayCoverBlur { get; set; }
        public bool OverlayShowVisualizer { get; set; } = true;
        public bool OverlaySplitArtistTitle { get; set; } = true;
        public bool OverlayShowPreviews { get; set; }
        public bool OverlayKeepLastSound { get; set; }
        public int OverlayHideDelaySeconds { get; set; } = 3;
        public IReadOnlyList<OverlayTheme> OverlayThemes { get; } = Enum.GetValues<OverlayTheme>();
        public IReadOnlyList<OverlayCover> OverlayCovers { get; } = Enum.GetValues<OverlayCover>();
        public string OverlayUrl => "http://127.0.0.1:7591/";
        public string OverlayStatusText => "Running â€” OBS can reach it at http://127.0.0.1:7591/";
        public string StatusText => "";
    }

    public static int Run(string output)
    {
        var app = new ProjectSoundboard.App.App();
        app.InitializeComponent();

        var view = new SettingsView { DataContext = new Stub(), Width = 1100, Height = 1500 };
        var host = new System.Windows.Controls.Border
        {
            Background = (Brush)app.FindResource("WindowBackgroundBrush"),
            Child = view
        };

        host.Measure(new Size(1100, 1500));
        host.Arrange(new Rect(0, 0, 1100, 1500));
        host.UpdateLayout();

        var bitmap = new RenderTargetBitmap(1100, 1500, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(host);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(output);
        encoder.Save(file);

        Console.WriteLine($"saved {output}");
        return 0;
    }
}

