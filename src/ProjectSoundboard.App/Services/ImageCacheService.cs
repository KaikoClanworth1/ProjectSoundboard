using System.IO;
using System.Windows.Media.Imaging;
using ProjectSoundboard.Core.Storage;

namespace ProjectSoundboard.App.Services;

/// <summary>
/// Decodes thumbnails once, at tile resolution, and hands out frozen bitmaps that can be
/// shared across every view. Decoding at the display size (rather than full resolution)
/// is what keeps a library of thousands of custom images from eating gigabytes.
/// </summary>
public sealed class ImageCacheService
{
    private sealed class Entry
    {
        public required BitmapSource Image { get; init; }
        public required long Bytes { get; init; }
        public required long Stamp { get; init; }
        public DateTime LastUsed { get; set; }

        /// <summary>When the file was last looked at to see whether it had changed.</summary>
        public long CheckedTick { get; set; }
    }

    private readonly Dictionary<string, Entry> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _gate = new();
    private long _bytes;

    /// <summary>Memory budget in bytes; least recently used images are evicted past it.</summary>
    public long BudgetBytes { get; set; } = 128L * 1024 * 1024;

    /// <summary>
    /// Whether decoded artwork is kept. Off means every tile decodes its image each time it
    /// is asked for: far slower to scroll, and the point of turning it off is to hold no
    /// artwork in memory at all. The setting existed but nothing read it.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Longest edge the cached bitmap is decoded to.</summary>
    public int DecodeSize { get; set; } = 256;

    public long UsedBytes { get { lock (_gate) return _bytes; } }
    public int Count { get { lock (_gate) return _cache.Count; } }

    /// <summary>
    /// Get a thumbnail, decoding it if necessary. Returns null when the file is missing
    /// or is not a readable image.
    /// </summary>
    private const int RecheckAfterMs = 5000;

    public BitmapSource? Get(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;

        // Straight from memory when the file was looked at a moment ago. Every tile asks
        // for its picture twice each time it is drawn — once for the picture and once to
        // see whether it has one — and each of those used to go to the disk to check the
        // file had not changed. Scrolling a grid of artwork was a disk request per tile,
        // twice, on the interface thread. Artwork only changes through this app, which
        // says so when it does, so checking every few seconds is more than enough.
        var now = Environment.TickCount64;

        lock (_gate)
        {
            if (_cache.TryGetValue(path, out var recent) && now - recent.CheckedTick < RecheckAfterMs)
            {
                recent.LastUsed = DateTime.UtcNow;
                return recent.Image;
            }
        }

        long stamp;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return null;
            stamp = info.LastWriteTimeUtc.Ticks;
        }
        catch { return null; }

        lock (_gate)
        {
            if (_cache.TryGetValue(path, out var hit) && hit.Stamp == stamp)
            {
                hit.LastUsed = DateTime.UtcNow;
                hit.CheckedTick = now;
                return hit.Image;
            }
        }

        var decoded = Decode(path);
        if (decoded is null) return null;

        // Hand it back without keeping it, so nothing accumulates.
        if (!Enabled) return decoded;

        var bytes = (long)decoded.PixelWidth * decoded.PixelHeight * 4;

        lock (_gate)
        {
            if (_cache.TryGetValue(path, out var stale)) _bytes -= stale.Bytes;

            _cache[path] = new Entry
            {
                Image = decoded,
                Bytes = bytes,
                Stamp = stamp,
                LastUsed = DateTime.UtcNow,
                CheckedTick = now
            };

            _bytes += bytes;
            EvictIfNeeded();
        }

        return decoded;
    }

    private BitmapSource? Decode(string path)
    {
        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();

            // OnLoad plus a stream copy means the file is not left locked, so the user can
            // still move or delete the original.
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.CreateOptions = BitmapCreateOptions.PreservePixelFormat;
            bitmap.DecodePixelWidth = DecodeSize;
            bitmap.UriSource = new Uri(path, UriKind.Absolute);
            bitmap.EndInit();
            bitmap.Freeze();

            return bitmap;
        }
        catch (Exception ex)
        {
            Log.Debug($"Could not decode image {Path.GetFileName(path)}: {ex.Message}");
            return null;
        }
    }

    private void EvictIfNeeded()
    {
        if (_bytes <= BudgetBytes) return;

        foreach (var key in _cache.OrderBy(kv => kv.Value.LastUsed).Select(kv => kv.Key).ToList())
        {
            if (_bytes <= BudgetBytes * 0.85) break;
            if (!_cache.Remove(key, out var removed)) continue;
            _bytes -= removed.Bytes;
        }
    }

    public void Invalidate(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        lock (_gate)
        {
            if (_cache.Remove(path, out var removed)) _bytes -= removed.Bytes;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _cache.Clear();
            _bytes = 0;
        }
    }
}
