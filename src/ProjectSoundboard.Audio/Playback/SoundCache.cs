using System.Collections.Concurrent;
using NAudio.Wave;
using ProjectSoundboard.Core.Storage;

namespace ProjectSoundboard.Audio.Playback;

/// <summary>A fully decoded sound held in memory, ready to play with zero disk latency.</summary>
public sealed class CachedSound
{
    public required string Path { get; init; }

    /// <summary>
    /// Interleaved 32-bit float samples at the engine mix format. May be slightly longer
    /// than the audio it holds — see <see cref="SampleCount"/>.
    /// </summary>
    public required float[] Data { get; init; }

    /// <summary>
    /// How much of <see cref="Data"/> is real audio.
    ///
    /// Kept separately so decoding does not have to end with a trim to the exact size. It
    /// used to build a List and then call ToArray, which meant holding two full copies at
    /// once — 66 MB for a 90 second sound — and leaving one of them as garbage on the large
    /// object heap, which is never compacted.
    /// </summary>
    public required long SampleCount { get; init; }

    public required int SampleRate { get; init; }
    public required int Channels { get; init; }

    public long Frames => SampleCount / Channels;
    public double DurationSeconds => (double)Frames / SampleRate;

    /// <summary>Memory actually held, which is what the budget cares about.</summary>
    public long Bytes => Data.LongLength * sizeof(float);

    /// <summary>Loudest sample in the file, used for normalisation.</summary>
    public float Peak { get; init; }

    internal long LastUsedTicks;

    /// <summary>Size and last-written time of the file this was decoded from.</summary>
    internal (long Size, long Ticks) Stamp;
}

/// <summary>
/// Decodes sounds once and keeps them in RAM under a byte budget, evicting least recently
/// used entries. This is what makes a soundboard feel instant: triggering a cached sound
/// costs a memory read, not a file open plus decode.
/// </summary>
public sealed class SoundCache
{
    private readonly ConcurrentDictionary<string, CachedSound> _cache =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, Lazy<CachedSound?>> _loading =
        new(StringComparer.OrdinalIgnoreCase);

    private long _bytes;

    public int SampleRate { get; private set; } = 48000;
    public int Channels { get; private set; } = 2;

    /// <summary>Memory budget in bytes. Sounds beyond it are streamed from disk instead.</summary>
    public long BudgetBytes { get; set; } = 256L * 1024 * 1024;

    /// <summary>Files longer than this are streamed rather than cached.</summary>
    public double MaxCacheableSeconds { get; set; } = 90;

    public long UsedBytes => Interlocked.Read(ref _bytes);
    public int Count => _cache.Count;

    public void Configure(int sampleRate, int channels)
    {
        if (SampleRate == sampleRate && Channels == channels) return;
        SampleRate = sampleRate;
        Channels = channels;
        Clear(); // Everything cached is in the old format.
    }

    public CachedSound? TryGet(string path)
    {
        if (!_cache.TryGetValue(path, out var sound)) return null;
        sound.LastUsedTicks = DateTime.UtcNow.Ticks;
        return sound;
    }

    /// <summary>
    /// Decode and cache <paramref name="path"/>. Returns null when the file is too long to
    /// cache or could not be decoded — the caller should stream it instead.
    /// Concurrent requests for the same path decode only once.
    /// </summary>
    public CachedSound? GetOrLoad(string path)
    {
        var existing = TryGet(path);

        if (existing is not null)
        {
            // Still the file that was decoded? A sound trimmed or re-exported in an editor
            // and saved over itself kept playing the old audio until the app was restarted,
            // because nothing ever looked at the file again once it was in memory.
            if (existing.Stamp == StampOf(path)) return existing;

            Remove(path);
        }

        var lazy = _loading.GetOrAdd(path, p => new Lazy<CachedSound?>(
            () => Decode(p), LazyThreadSafetyMode.ExecutionAndPublication));

        try
        {
            var sound = lazy.Value;
            if (sound is null) return null;

            if (_cache.TryAdd(path, sound))
            {
                Interlocked.Add(ref _bytes, sound.Bytes);
                EvictIfNeeded();
            }

            sound.LastUsedTicks = DateTime.UtcNow.Ticks;
            return sound;
        }
        finally
        {
            _loading.TryRemove(path, out _);
        }
    }

    private CachedSound? Decode(string path)
    {
        try
        {
            using var source = AudioFileFactory.Open(path, SampleRate, Channels);

            if (source.Duration.TotalSeconds > MaxCacheableSeconds)
            {
                Log.Debug($"{Path.GetFileName(path)} is {source.Duration.TotalSeconds:F0}s — streaming instead of caching.");
                return null;
            }

            // Decoded straight into one array of the right size. The length is known from the
            // duration, so there is no reason to build a growing list and copy it at the end
            // — that held two full copies of the audio at the same moment and left the larger
            // one as garbage on the large object heap.
            var chunkSamples = SampleRate * Channels / 2;
            var expected = (long)(source.Duration.TotalSeconds * SampleRate * Channels);

            // A chunk of slack absorbs the usual disagreement between a header's duration and
            // what actually decodes, without a second allocation.
            var data = new float[Math.Max(1024, expected + chunkSamples)];

            var count = 0L;
            var peak = 0f;

            while (true)
            {
                // Grown only when there is genuinely no room left. Checking for less than a
                // full chunk instead meant doubling at the tail of every file, purely because
                // the last read was going to be a short one — a 92 second sound came out
                // holding 68 MB for 35 MB of audio.
                if (data.LongLength == count)
                {
                    var bigger = new float[data.LongLength * 2];
                    Array.Copy(data, bigger, count);
                    data = bigger;
                }

                var room = (int)Math.Min(chunkSamples, data.LongLength - count);
                var read = source.Provider.Read(data, (int)count, room);
                if (read <= 0) break;

                var end = count + read;
                for (var i = count; i < end; i++)
                {
                    var abs = Math.Abs(data[i]);
                    if (abs > peak) peak = abs;
                }

                count = end;
            }

            if (count == 0) return null;

            return new CachedSound
            {
                Path = path,
                Data = data,
                SampleCount = count,
                SampleRate = SampleRate,
                Channels = Channels,
                Peak = peak,
                Stamp = StampOf(path)
            };
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not cache {Path.GetFileName(path)}: {ex.Message}");
            return null;
        }
    }

    /// <summary>Warm the cache in the background (used for favourites and frequent sounds).</summary>
    public Task PreloadAsync(IEnumerable<string> paths, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            foreach (var path in paths)
            {
                if (ct.IsCancellationRequested) return;
                if (UsedBytes >= BudgetBytes) return;
                if (!File.Exists(path)) continue;
                GetOrLoad(path);
            }
        }, ct);
    }

    private void EvictIfNeeded()
    {
        if (UsedBytes <= BudgetBytes) return;

        var victims = _cache.Values
            .OrderBy(s => s.LastUsedTicks)
            .ToList();

        foreach (var victim in victims)
        {
            if (UsedBytes <= BudgetBytes * 0.9) break;
            if (!_cache.TryRemove(victim.Path, out var removed)) continue;
            Interlocked.Add(ref _bytes, -removed.Bytes);
        }

        Log.Debug($"Sound cache trimmed to {UsedBytes / 1024 / 1024} MB ({_cache.Count} sounds).");
    }

    private static (long Size, long Ticks) StampOf(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? (info.Length, info.LastWriteTimeUtc.Ticks) : default;
        }
        catch
        {
            return default;
        }
    }

    public void Remove(string path)
    {
        if (_cache.TryRemove(path, out var removed))
            Interlocked.Add(ref _bytes, -removed.Bytes);
    }

    public void Clear()
    {
        _cache.Clear();
        Interlocked.Exchange(ref _bytes, 0);
    }

    public WaveFormat Format => WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, Channels);
}
