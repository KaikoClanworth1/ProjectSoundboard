using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using ProjectSoundboard.Audio;
using ProjectSoundboard.Audio.Playback;
using ProjectSoundboard.Core.Library;
using ProjectSoundboard.Core.Models;
using ProjectSoundboard.Core.Storage;

namespace ProjectSoundboard.App.Services;

/// <summary>
/// The "now playing" card for OBS. OBS adds it as a Browser source pointed at a page served
/// from here, and the page asks a few times a second what is playing.
///
/// A plain socket rather than <c>HttpListener</c>: HttpListener goes through http.sys, which
/// wants an administrator-registered URL reservation for anything but one exact host name,
/// and "it works on localhost but not on 127.0.0.1" is not something to make a streamer
/// debug. Three GET routes do not need a web framework.
///
/// Bound to the loopback addresses only. Nothing here should be reachable from the network:
/// it hands out the names of whatever you are playing.
/// </summary>
public sealed class StreamOverlayServer : IDisposable
{
    private const string PageResource = "StreamOverlay.html";

    /// <summary>How long "Show a test card" keeps a card up for.</summary>
    private static readonly TimeSpan TestLength = TimeSpan.FromSeconds(8);

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    /// <summary>"Artist - Title", with any of the dashes people actually type.</summary>
    private static readonly Regex ArtistTitle = new(@"\s+[-–—]\s+", RegexOptions.Compiled);

    /// <summary>Only a real colour reaches the page's CSS.</summary>
    private static readonly Regex HexColor = new("^#?([0-9a-fA-F]{6}|[0-9a-fA-F]{3})$", RegexOptions.Compiled);

    private readonly SettingsService _settings;
    private readonly LibraryService _library;
    private readonly AudioEngine _engine;
    private readonly Lock _gate = new();
    private readonly List<TcpListener> _listeners = new();
    private readonly Lazy<byte[]> _page = new(LoadPage);

    private CancellationTokenSource? _cts;
    private int _runningPort;
    private volatile TestCard? _test;
    private bool _disposed;

    private sealed record TestCard(SoundEntry? Entry, string Key, DateTime StartedUtc);

    public StreamOverlayServer(SettingsService settings, LibraryService library, AudioEngine engine)
    {
        _settings = settings;
        _library = library;
        _engine = engine;
    }

    /// <summary>Raised when the server starts, stops or fails to start.</summary>
    public event EventHandler? StatusChanged;

    public bool IsRunning { get; private set; }

    /// <summary>Why the server is not running when it was asked to, in words for the user.</summary>
    public string? LastError { get; private set; }

    public int Port => IsRunning ? _runningPort : _settings.Settings.Overlay.Port;

    /// <summary>What to paste into OBS.</summary>
    public string Url => $"http://127.0.0.1:{Port}/";

    // -----------------------------------------------------------------------
    // Lifecycle
    // -----------------------------------------------------------------------

    /// <summary>
    /// Start, stop or move the server to match the settings. Only switching it on or off and
    /// changing the port need this; everything about the look is read on every request.
    /// </summary>
    public void Apply()
    {
        var overlay = _settings.Settings.Overlay;

        lock (_gate)
        {
            if (_disposed) return;

            if (!overlay.Enabled)
            {
                if (!IsRunning && LastError is null) return;
                StopCore();
                LastError = null;
            }
            else
            {
                if (IsRunning && _runningPort == overlay.Port) return;
                StopCore();
                StartCore(overlay.Port);
            }
        }

        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Put a card up for a few seconds without playing anything, so the source can be
    /// positioned in OBS without the sound going out over the stream.
    /// </summary>
    public void ShowTestCard(SoundEntry? entry = null)
    {
        entry ??= PickTestSound();
        _test = new TestCard(entry, $"test:{Guid.NewGuid():N}", DateTime.UtcNow);
    }

    private SoundEntry? PickTestSound()
    {
        var sounds = _library.Sounds.Where(s => !s.IsMissing).ToList();
        var withArt = sounds.Where(s => s.ImagePath is { } p && File.Exists(p)).ToList();
        var pool = withArt.Count > 0 ? withArt : sounds;
        return pool.Count == 0 ? null : pool[Random.Shared.Next(pool.Count)];
    }

    private void StartCore(int port)
    {
        if (port is < 1024 or > 65535)
        {
            LastError = "Choose a port between 1024 and 65535.";
            return;
        }

        try
        {
            var v4 = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
            v4.Start();
            _listeners.Add(v4);
        }
        catch (SocketException ex)
        {
            LastError = ex.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied
                ? $"Port {port} is already in use by another program. Choose a different one."
                : $"Could not start the overlay: {ex.Message}";

            Log.Warn($"Stream overlay could not listen on port {port}: {ex.Message}");
            StopCore();
            return;
        }

        // A nicety, not a requirement: "localhost" can resolve to ::1 first, and answering
        // there saves the browser a failed attempt before it falls back to 127.0.0.1.
        if (Socket.OSSupportsIPv6)
        {
            try
            {
                var v6 = new TcpListener(IPAddress.IPv6Loopback, port) { ExclusiveAddressUse = true };
                v6.Start();
                _listeners.Add(v6);
            }
            catch (Exception ex)
            {
                Log.Debug($"Stream overlay: no IPv6 loopback on port {port} ({ex.Message}).");
            }
        }

        _cts = new CancellationTokenSource();
        _runningPort = port;
        IsRunning = true;
        LastError = null;

        foreach (var listener in _listeners)
            _ = AcceptLoopAsync(listener, _cts.Token);

        Log.Info($"Stream overlay is serving {Url}");
    }

    private void StopCore()
    {
        try { _cts?.Cancel(); } catch { /* ignore */ }
        _cts?.Dispose();
        _cts = null;

        foreach (var listener in _listeners)
        {
            try { listener.Stop(); } catch { /* ignore */ }
        }

        _listeners.Clear();

        if (IsRunning) Log.Info("Stream overlay stopped.");
        IsRunning = false;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            StopCore();
        }
    }

    // -----------------------------------------------------------------------
    // HTTP
    // -----------------------------------------------------------------------

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;

            try
            {
                client = await listener.AcceptTcpClientAsync(ct);
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (Exception ex)
            {
                Log.Debug($"Stream overlay accept failed: {ex.Message}");
                continue;
            }

            _ = ServeAsync(client, ct);
        }
    }

    /// <summary>
    /// One connection, kept alive for as long as the browser wants it. OBS asks several
    /// times a second, and a fresh connection for each would be churn for no reason.
    /// </summary>
    private async Task ServeAsync(TcpClient client, CancellationToken ct)
    {
        using var owned = client;

        try
        {
            client.NoDelay = true;
            var stream = client.GetStream();
            var buffer = new byte[8192];
            var filled = 0;

            while (!ct.IsCancellationRequested)
            {
                int end;
                while ((end = HeaderEnd(buffer, filled)) < 0)
                {
                    // Requests here are a line and a few headers. Anything that fills 8 KB
                    // without ending is not something this page sent.
                    if (filled == buffer.Length) return;

                    using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    idle.CancelAfter(TimeSpan.FromSeconds(30));

                    var read = await stream.ReadAsync(buffer.AsMemory(filled), idle.Token);
                    if (read == 0) return;
                    filled += read;
                }

                var head = Encoding.ASCII.GetString(buffer, 0, end);

                var consumed = end + 4;
                Buffer.BlockCopy(buffer, consumed, buffer, 0, filled - consumed);
                filled -= consumed;

                var keepAlive = !head.Contains("connection: close", StringComparison.OrdinalIgnoreCase);
                var (response, isHead) = Route(head);

                await WriteAsync(stream, response, keepAlive, isHead, ct);
                if (!keepAlive) return;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException
                                       or ObjectDisposedException)
        {
            // The browser went away, or we are shutting down. Both are normal.
        }
        catch (Exception ex)
        {
            Log.Debug($"Stream overlay request failed: {ex.Message}");
        }
    }

    private static int HeaderEnd(byte[] buffer, int length)
    {
        for (var i = 0; i + 3 < length; i++)
        {
            if (buffer[i] == '\r' && buffer[i + 1] == '\n' && buffer[i + 2] == '\r' && buffer[i + 3] == '\n')
                return i;
        }

        return -1;
    }

    private sealed record Response(int Status, string ContentType, byte[] Body, string CacheControl = "no-store");

    private (Response, bool IsHead) Route(string head)
    {
        var lineEnd = head.IndexOf('\r');
        var parts = (lineEnd >= 0 ? head[..lineEnd] : head).Split(' ');

        if (parts.Length < 2) return (Text(400, "Bad request"), false);

        var method = parts[0];
        var isHead = method == "HEAD";
        if (method != "GET" && !isHead) return (Text(405, "Only GET is supported"), false);

        var target = parts[1];
        var query = target.IndexOf('?');
        var path = query >= 0 ? target[..query] : target;

        try
        {
            return (path switch
            {
                "/" or "/overlay" or "/index.html" => new Response(200, "text/html; charset=utf-8", _page.Value),
                "/api/state" => new Response(200, "application/json; charset=utf-8", State()),
                "/favicon.ico" => new Response(204, "image/x-icon", []),
                _ when path.StartsWith("/art/", StringComparison.Ordinal) => Artwork(path["/art/".Length..]),
                _ => Text(404, "Not found")
            }, isHead);
        }
        catch (Exception ex)
        {
            Log.Debug($"Stream overlay could not answer {path}: {ex.Message}");
            return (Text(500, "Something went wrong"), isHead);
        }
    }

    private static Response Text(int status, string text) =>
        new(status, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(text));

    private static async Task WriteAsync(NetworkStream stream, Response response, bool keepAlive, bool isHead,
                                         CancellationToken ct)
    {
        var header =
            $"HTTP/1.1 {response.Status} {Reason(response.Status)}\r\n" +
            $"Content-Type: {response.ContentType}\r\n" +
            $"Content-Length: {response.Body.Length}\r\n" +
            $"Cache-Control: {response.CacheControl}\r\n" +
            "Access-Control-Allow-Origin: *\r\n" +
            "X-Content-Type-Options: nosniff\r\n" +
            $"Connection: {(keepAlive ? "keep-alive" : "close")}\r\n\r\n";

        await stream.WriteAsync(Encoding.ASCII.GetBytes(header), ct);
        if (!isHead && response.Body.Length > 0) await stream.WriteAsync(response.Body, ct);
        await stream.FlushAsync(ct);
    }

    private static string Reason(int status) => status switch
    {
        200 => "OK",
        204 => "No Content",
        400 => "Bad Request",
        404 => "Not Found",
        405 => "Method Not Allowed",
        _ => "Internal Server Error"
    };

    private static byte[] LoadPage()
    {
        using var stream = typeof(StreamOverlayServer).Assembly.GetManifestResourceStream(PageResource);
        if (stream is null) return Encoding.UTF8.GetBytes("<!doctype html><title>Overlay missing</title>");

        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    // -----------------------------------------------------------------------
    // What the page is told
    // -----------------------------------------------------------------------

    private byte[] State()
    {
        var overlay = _settings.Settings.Overlay;

        var state = new
        {
            settings = new
            {
                theme = overlay.Theme,
                cover = overlay.Cover,
                magicColors = overlay.MagicColors,
                tintColor = HexColor.IsMatch(overlay.TintColor ?? "")
                    ? "#" + overlay.TintColor!.TrimStart('#')
                    : "#1DB954",
                coverGlow = overlay.CoverGlow,
                coverBlur = overlay.CoverBlur,
                showVisualizer = overlay.ShowVisualizer,
                keepLastSound = overlay.KeepLastSound,
                hideDelaySeconds = Math.Clamp(overlay.HideDelaySeconds, 0, 60)
            },
            track = CurrentTrack(overlay)
        };

        return JsonSerializer.SerializeToUtf8Bytes(state, Json);
    }

    private object? CurrentTrack(StreamOverlaySettings overlay)
    {
        if (_test is { } test)
        {
            var elapsed = DateTime.UtcNow - test.StartedUtc;
            if (elapsed < TestLength)
            {
                return Describe(test.Entry, test.Entry?.DisplayName ?? "Project Soundboard", test.Key,
                                elapsed.TotalSeconds, TestLength.TotalSeconds, playing: true, overlay);
            }

            _test = null;
        }

        var handles = _engine.Active
            .Where(h => !h.IsCompleted && (overlay.ShowPreviews || !h.IsPreview))
            .OrderByDescending(h => h.StartedUtc)
            .ToList();

        // The newest sound that is actually making a noise; a paused one only when that is
        // all there is.
        var handle = handles.FirstOrDefault(h => !h.IsPaused) ?? handles.FirstOrDefault();
        if (handle is null) return null;

        return Describe(_library.GetById(handle.SoundId), handle.DisplayName,
                        $"{handle.SoundId}:{handle.StartedUtc.Ticks}",
                        handle.PositionSeconds, handle.LengthSeconds, !handle.IsPaused, overlay);
    }

    private object Describe(SoundEntry? entry, string fallbackName, string key, double position,
                            double duration, bool playing, StreamOverlaySettings overlay)
    {
        var name = entry?.DisplayName ?? fallbackName;
        var title = name;
        string? subtitle = null;

        if (overlay.SplitArtistTitle)
        {
            var split = ArtistTitle.Split(name, 2);
            if (split.Length == 2 && split[0].Trim().Length > 0 && split[1].Trim().Length > 0)
            {
                subtitle = split[0].Trim();
                title = split[1].Trim();
            }
        }

        subtitle ??= GroupName(entry) ?? "Project Soundboard";

        string? art = null;
        if (entry?.ImagePath is { } image && File.Exists(image))
        {
            // The version makes a replaced picture show up, rather than the browser's copy.
            art = $"/art/{Uri.EscapeDataString(entry.Id)}?v={File.GetLastWriteTimeUtc(image).Ticks}";
        }

        return new
        {
            key,
            id = entry?.Id,
            title,
            subtitle,
            art,
            emoji = string.IsNullOrWhiteSpace(entry?.Emoji) ? null : entry!.Emoji,
            initial = ImageStore.InitialFor(name),
            color = ImageStore.AutoColor(entry?.OriginalNameWithoutExtension ?? name),
            position = Math.Max(0, position),
            duration = Math.Max(0, duration),
            playing
        };
    }

    private string? GroupName(SoundEntry? entry)
    {
        if (entry?.GroupId is not { } groupId) return null;
        return _library.Groups.FirstOrDefault(g => g.Id == groupId)?.Name;
    }

    private Response Artwork(string escapedId)
    {
        var entry = _library.GetById(Uri.UnescapeDataString(escapedId));

        // Only ever a sound's own artwork, looked up by id — never a path from the request.
        if (entry?.ImagePath is not { } image || !File.Exists(image)) return Text(404, "No artwork");

        var type = Path.GetExtension(image).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".bmp" => "image/bmp",
            ".webp" => "image/webp",
            _ => "image/png"
        };

        return new Response(200, type, File.ReadAllBytes(image), "public, max-age=86400");
    }
}
