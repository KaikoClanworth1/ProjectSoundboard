using System.Collections.Concurrent;
using ProjectSoundboard.Core.Models;
using ProjectSoundboard.Core.Storage;

namespace ProjectSoundboard.Core.Library;

public sealed class ScanProgress
{
    public int Discovered { get; init; }
    public int Processed { get; init; }
    public int Added { get; init; }
    public int Removed { get; init; }
    public string? CurrentFolder { get; init; }
    public bool IsComplete { get; init; }
}

/// <summary>
/// Owns the library: folder scanning, live folder watching, and all metadata mutations.
/// All public members are safe to call from any thread; change notifications are raised
/// on a background thread and marshalled by the UI layer.
/// </summary>
public sealed class LibraryService : IDisposable
{
    private readonly SettingsService _settings;
    private readonly Lock _gate = new();

    private LibraryData _data = new();

    /// <summary>Fast path lookup, keyed by normalised absolute path.</summary>
    private readonly Dictionary<string, SoundEntry> _byPath =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, SoundEntry> _byId = new(StringComparer.Ordinal);

    private readonly List<FileSystemWatcher> _watchers = new();
    private readonly ConcurrentDictionary<string, byte> _pendingPaths = new();
    private System.Threading.Timer? _debounceTimer;
    private bool _dirty;
    private int _scanning;

    public LibraryService(SettingsService settings) => _settings = settings;

    /// <summary>Raised whenever the set of sounds or groups changed in a way the UI must reflect.</summary>
    public event EventHandler? LibraryChanged;

    /// <summary>Raised repeatedly during a scan.</summary>
    public event EventHandler<ScanProgress>? ScanProgressChanged;

    public bool IsScanning => Volatile.Read(ref _scanning) != 0;

    // -----------------------------------------------------------------------
    // Snapshots
    // -----------------------------------------------------------------------

    public IReadOnlyList<SoundEntry> Sounds
    {
        get { lock (_gate) return _data.Sounds.ToArray(); }
    }

    public IReadOnlyList<SoundGroup> Groups
    {
        get { lock (_gate) return _data.Groups.ToArray(); }
    }

    public int Count
    {
        get { lock (_gate) return _data.Sounds.Count; }
    }

    public SoundEntry? GetById(string id)
    {
        lock (_gate) return _byId.TryGetValue(id, out var e) ? e : null;
    }

    public SoundEntry? GetByPath(string path)
    {
        lock (_gate) return _byPath.TryGetValue(Normalize(path), out var e) ? e : null;
    }

    public IReadOnlyList<SoundEntry> GetHistory(int limit)
    {
        lock (_gate)
        {
            return _data.History
                .Take(limit)
                .Select(id => _byId.TryGetValue(id, out var e) ? e : null)
                .Where(e => e is not null)
                .Select(e => e!)
                .ToArray();
        }
    }

    // -----------------------------------------------------------------------
    // Persistence
    // -----------------------------------------------------------------------

    public void Load()
    {
        AppPaths.EnsureCreated();
        var data = JsonStore.Load(AppPaths.LibraryFile, () => new LibraryData());

        lock (_gate)
        {
            _data = data;
            RebuildIndexes();
        }

        Log.Info($"Library loaded: {data.Sounds.Count} sounds, {data.Groups.Count} groups.");
    }

    public void Save()
    {
        // Taking the copy and writing it are one step, under one lock. Saves now come from
        // more than one thread, and without this the copy taken first could be the one
        // written last — an older library over a newer one, with nothing left marked as
        // needing to be saved again.
        lock (_saveGate)
        {
            LibraryData snapshot;
            lock (_gate)
            {
                _dirty = false;
                snapshot = new LibraryData
                {
                    SchemaVersion = _data.SchemaVersion,
                    Sounds = _data.Sounds.ToList(),
                    Groups = _data.Groups.ToList(),
                    History = _data.History.ToList(),
                    LastScanUtc = _data.LastScanUtc
                };
            }

            try
            {
                JsonStore.Save(AppPaths.LibraryFile, snapshot);
            }
            catch
            {
                // Not on disk, so still changed. Without this a save that failed was the
                // last anybody heard of it, and closing the app skipped it as already done.
                lock (_gate) _dirty = true;
                throw;
            }
        }
    }

    private readonly Lock _saveGate = new();

    /// <summary>
    /// Write the library out now if anything has changed, and wait for it. For shutting
    /// down, and anywhere else that needs to know it is on disk before carrying on.
    /// </summary>
    public void SaveIfDirty()
    {
        // A save already under way took its copy of the library before whatever has
        // changed since, so it is waited for rather than raced.
        try { _backgroundSave?.Wait(TimeSpan.FromSeconds(10)); }
        catch { /* it logs its own failure and leaves the library marked as changed */ }

        bool dirty;
        lock (_gate) dirty = _dirty;
        if (dirty) Save();
    }

    /// <summary>
    /// Long enough to gather up a slider being dragged or a run of sounds being played,
    /// short enough that losing power loses next to nothing.
    /// </summary>
    private const int SaveAfterMs = 3000;

    private Task? _backgroundSave;
    private long _saveDueTick;
    private int _savingInBackground;

    /// <summary>
    /// Write the library out if something changed a few seconds ago, without making the
    /// caller wait. Safe to call as often as you like, which is the point: it is called
    /// twenty times a second from the interface.
    ///
    /// It used to be <see cref="SaveIfDirty"/> that was called there, and that writes the
    /// whole library — a megabyte for a thousand sounds, and it grows with every one — on
    /// the calling thread, the moment anything is marked as changed. Playing a sound
    /// changes its play count, so every sound played froze the interface for a full save
    /// within a twentieth of a second, and dragging a volume slider did it over and over
    /// for as long as the drag lasted.
    ///
    /// Now a change is written three seconds after it is first seen, along with however
    /// many more arrive in the meantime, and on another thread.
    /// </summary>
    public void SaveIfDue()
    {
        bool dirty;
        lock (_gate) dirty = _dirty;

        if (!dirty)
        {
            _saveDueTick = 0;
            return;
        }

        var now = Environment.TickCount64;

        if (_saveDueTick == 0)
        {
            _saveDueTick = now + SaveAfterMs;
            return;
        }

        if (now < _saveDueTick) return;
        if (Interlocked.Exchange(ref _savingInBackground, 1) != 0) return;

        _saveDueTick = 0;

        _backgroundSave = Task.Run(() =>
        {
            try
            {
                Save();
            }
            catch (Exception ex)
            {
                // Still changed, as far as anybody knows, so it is tried again next time.
                MarkDirty();
                Log.Warn($"Saving the library in the background failed: {ex.Message}");
            }
            finally
            {
                Volatile.Write(ref _savingInBackground, 0);
            }
        });
    }

    private void MarkDirty()
    {
        lock (_gate) _dirty = true;
    }

    private void RebuildIndexes()
    {
        _byPath.Clear();
        _byId.Clear();
        foreach (var s in _data.Sounds)
        {
            _byPath[Normalize(s.FilePath)] = s;
            _byId[s.Id] = s;
        }
    }

    private static string Normalize(string path)
    {
        try { return Path.GetFullPath(path).TrimEnd('\\', '/'); }
        catch { return path; }
    }

    // -----------------------------------------------------------------------
    // Scanning
    // -----------------------------------------------------------------------

    /// <summary>
    /// Walk every enabled library folder and reconcile the index with what is on disk.
    /// Safe to call repeatedly; concurrent calls are collapsed into one.
    /// </summary>
    public async Task ScanAsync(CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref _scanning, 1) != 0) return;

        try
        {
            var wanted = _settings.Settings.Library.Folders
                .Where(f => f.Enabled && !string.IsNullOrWhiteSpace(f.Path))
                .ToList();

            // Only the folders that can be read right now. One on a drive that is unplugged
            // or still spinning up has no files to list, and taking that at face value meant
            // every sound in it was written off: marked missing, or removed outright along
            // with whatever had been set on it. A folder that is not there is unknown, not
            // empty, and its sounds are left exactly as they are until it can be looked at.
            var folders = new List<LibraryFolder>();

            foreach (var folder in wanted)
            {
                if (Directory.Exists(folder.Path)) folders.Add(folder);
                else Log.Warn($"Library folder is not available, so it was not scanned: {folder.Path}");
            }

            bool dirtyBefore;
            int groupsBefore;
            lock (_gate)
            {
                dirtyBefore = _dirty;
                groupsBefore = _data.Groups.Count;
            }

            var extensions = new HashSet<string>(
                _settings.Settings.Library.Extensions.Select(e => e.ToLowerInvariant()),
                StringComparer.OrdinalIgnoreCase);

            var found = new ConcurrentDictionary<string, LibraryFolder>(StringComparer.OrdinalIgnoreCase);

            await Task.Run(() =>
            {
                var options = new ParallelOptions
                {
                    CancellationToken = ct,
                    MaxDegreeOfParallelism = Math.Max(1, _settings.Settings.Performance.ScanThreads)
                };

                Parallel.ForEach(folders, options, folder =>
                {
                    Report(new ScanProgress { CurrentFolder = folder.Path, Discovered = found.Count });

                    foreach (var file in EnumerateAudioFiles(folder.Path, folder.Recursive, extensions, ct))
                    {
                        found[Normalize(file)] = folder;
                    }
                });
            }, ct).ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();

            // Groups have to exist before entries can point at them, and creating them from
            // the parallel loop below would race, so resolve them all up front.
            var groupByPath = BuildSubfolderGroups(found);

            // --- work out what changed -------------------------------------
            List<string> newPaths;
            List<SoundEntry> gone;
            List<SoundEntry> stale;

            lock (_gate)
            {
                newPaths = found.Keys.Where(p => !_byPath.ContainsKey(p)).ToList();

                // A sound disappears only if it lived under a folder we just scanned.
                var roots = folders.Select(f => Normalize(f.Path)).ToList();
                gone = _data.Sounds
                    .Where(s => !found.ContainsKey(Normalize(s.FilePath))
                                && roots.Any(r => IsUnder(s.FilePath, r)))
                    .ToList();

                stale = _data.Sounds
                    .Where(s => found.ContainsKey(Normalize(s.FilePath)))
                    .ToList();
            }

            // Asking the disk about every file is done out here, not inside the lock above.
            // The interface takes that lock many times a second, and waiting behind a look
            // at every file in the library is a freeze that grows with the library.
            var present = stale;
            stale = present.Where(AudioFileMetadataReader.NeedsRefresh).ToList();

            // --- create entries for new files (metadata read in parallel) ---
            var created = new ConcurrentBag<SoundEntry>();
            var processed = 0;

            await Task.Run(() =>
            {
                var options = new ParallelOptions
                {
                    CancellationToken = ct,
                    MaxDegreeOfParallelism = Math.Max(1, _settings.Settings.Performance.ScanThreads)
                };

                Parallel.ForEach(newPaths, options, path =>
                {
                    var folder = found[path];
                    var entry = new SoundEntry
                    {
                        FilePath = path,
                        GroupId = groupByPath.TryGetValue(path, out var derived)
                            ? derived
                            : folder.DefaultGroupId
                    };

                    AudioFileMetadataReader.Populate(entry);

                    if (_settings.Settings.Library.AutoTagFromFolderName)
                    {
                        var tag = DeriveFolderTag(path, folder.Path);
                        if (tag is not null) entry.Tags.Add(tag);
                    }

                    created.Add(entry);

                    var n = Interlocked.Increment(ref processed);
                    if (n % 64 == 0)
                    {
                        Report(new ScanProgress
                        {
                            Discovered = newPaths.Count,
                            Processed = n,
                            Added = n
                        });
                    }
                });

                Parallel.ForEach(stale, options, entry => AudioFileMetadataReader.Populate(entry));
            }, ct).ConfigureAwait(false);

            // --- commit -----------------------------------------------------
            var newcomers = created.ToList();
            var renamed = 0;

            var changed = stale.Count > 0;

            lock (_gate)
            {
                renamed = TakeBackMoved(gone, newcomers);

                // A file that is there is not missing. The flag was only ever cleared when
                // the file had also changed, so one that simply came back — a drive plugged
                // in again, something restored from the Recycle Bin — stayed greyed out and
                // refused to play until it was repaired by hand.
                foreach (var entry in present)
                {
                    if (!entry.IsMissing) continue;

                    entry.IsMissing = false;
                    changed = true;
                }

                changed |= renamed > 0 || newcomers.Count > 0;

                foreach (var entry in newcomers)
                {
                    var key = Normalize(entry.FilePath);
                    if (_byPath.ContainsKey(key)) continue;
                    _data.Sounds.Add(entry);
                    _byPath[key] = entry;
                    _byId[entry.Id] = entry;
                }

                // Sounds that were already known but have no group yet: file them under the
                // subfolder they live in. Anything the user placed by hand is left alone.
                foreach (var (path, groupId) in groupByPath)
                {
                    if (!_byPath.TryGetValue(path, out var existing)) continue;
                    if (existing.GroupId is not null) continue;

                    existing.GroupId = groupId;
                    changed = true;
                }

                foreach (var entry in gone)
                {
                    // Keep customised entries around and flag them so the user can repair
                    // or remove them deliberately; drop untouched ones silently.
                    if (HasUserData(entry))
                    {
                        // One that was already known to be missing is not news.
                        if (entry.IsMissing) continue;

                        entry.IsMissing = true;
                        changed = true;
                    }
                    else
                    {
                        _data.Sounds.Remove(entry);
                        _byPath.Remove(Normalize(entry.FilePath));
                        _byId.Remove(entry.Id);
                        changed = true;
                    }
                }

                _data.LastScanUtc = DateTime.UtcNow;

                // Groups made or filled in on the way count too.
                changed |= _data.Groups.Count != groupsBefore || (_dirty && !dirtyBefore);

                if (changed) _dirty = true;
            }

            // Only when there is something to write. Every start used to end its scan by
            // saving the whole library and telling the interface to rebuild every list it
            // has, including on every start where nothing on disk had moved.
            if (changed) Save();

            Report(new ScanProgress
            {
                Discovered = found.Count,
                Processed = newPaths.Count,
                Added = created.Count,
                Removed = gone.Count,
                IsComplete = true
            });

            Log.Info($"Scan complete: {found.Count} files on disk, {newcomers.Count} added, " +
                     $"{renamed} renamed, {gone.Count} removed/missing.");

            if (changed) LibraryChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (OperationCanceledException)
        {
            Log.Info("Scan cancelled.");
        }
        catch (Exception ex)
        {
            Log.Error("Scan failed", ex);
        }
        finally
        {
            Volatile.Write(ref _scanning, 0);
        }
    }

    private void Report(ScanProgress progress) => ScanProgressChanged?.Invoke(this, progress);

    /// <summary>
    /// Work out which group each discovered file belongs in, creating the groups as needed,
    /// for folders that have "make groups from subfolders" turned on.
    ///
    /// Only the first level counts: <c>Root/OST/Series/track.mp3</c> lands in "OST", not in a
    /// nested "Series". Files sitting directly in the root are left ungrouped.
    /// </summary>
    private Dictionary<string, string> BuildSubfolderGroups(
        IReadOnlyDictionary<string, LibraryFolder> found)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!found.Values.Any(f => f.GroupFromSubfolders)) return result;

        lock (_gate)
        {
            var byName = _data.Groups
                .Where(g => g.ParentId is null)
                .GroupBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            foreach (var (path, folder) in found)
            {
                if (!folder.GroupFromSubfolders) continue;

                var name = FirstLevelFolderName(path, folder.Path);
                if (name is null) continue;

                var backing = Path.Combine(folder.Path, name);

                if (!byName.TryGetValue(name, out var group))
                {
                    group = new SoundGroup
                    {
                        Name = name,
                        SortOrder = _data.Groups.Count,
                        FolderPath = backing
                    };

                    _data.Groups.Add(group);
                    byName[name] = group;
                    _dirty = true;
                }
                else if (string.IsNullOrWhiteSpace(group.FolderPath))
                {
                    // Filled in for groups made before groups had folders. This is the one
                    // that matters in practice: a library already organised into subfolders
                    // has all its groups from before, and without this none of them would
                    // have anywhere for a download to go.
                    group.FolderPath = backing;
                    _dirty = true;
                }

                result[path] = group.Id;
            }
        }

        return result;
    }

    /// <summary>The first folder below <paramref name="rootPath"/>, or null if the file sits in it.</summary>
    private static string? FirstLevelFolderName(string filePath, string rootPath)
    {
        try
        {
            var dir = Path.GetDirectoryName(filePath);
            if (dir is null) return null;

            var relative = Path.GetRelativePath(rootPath, dir);
            if (relative is "." or "") return null;
            if (relative.StartsWith("..", StringComparison.Ordinal)) return null;

            var first = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .FirstOrDefault(p => p.Length > 0);

            return string.IsNullOrWhiteSpace(first) ? null : first;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Drop every sound that lives under <paramref name="folderPath"/> and is not also
    /// covered by one of the folders still in the library.
    ///
    /// The scan cannot do this on its own: it only considers a sound missing if it sits
    /// under a folder that is still being watched, which is deliberate so a disconnected
    /// drive does not wipe entries — but it also meant removing a folder left its sounds
    /// behind forever.
    /// </summary>
    public int RemoveSoundsUnder(string folderPath, IEnumerable<string> remainingFolders)
    {
        var root = Normalize(folderPath);
        var keep = remainingFolders.Select(Normalize).ToList();

        List<SoundEntry> doomed;

        lock (_gate)
        {
            doomed = _data.Sounds
                .Where(s => IsUnder(s.FilePath, root) || Normalize(s.FilePath).Equals(root, StringComparison.OrdinalIgnoreCase))
                .Where(s => !keep.Any(k => IsUnder(s.FilePath, k)))
                .ToList();
        }

        if (doomed.Count == 0) return 0;

        RemoveFromLibrary(doomed);
        Log.Info($"Removed {doomed.Count} sound(s) that lived under {folderPath}.");
        return doomed.Count;
    }

    /// <summary>
    /// Files that did not disappear, they moved.
    ///
    /// Renaming a file makes it look like two events at once: one path gone, another arrived.
    /// Taken at face value the old entry is kept as missing — everything in a library has a
    /// group, so everything counts as customised — and the same sound is added again beside
    /// it as a stranger, with none of its hotkeys, artwork or name.
    ///
    /// Renaming and moving both leave the size and the last-written time exactly as they
    /// were, so a gone entry and a new file that agree on both are the same file. Only where
    /// exactly one new file matches: two copies of a sound are not worth guessing between,
    /// and being wrong would move somebody's hotkey onto the wrong sound.
    /// </summary>
    private int TakeBackMoved(List<SoundEntry> gone, List<SoundEntry> arrived)
    {
        if (gone.Count == 0) return 0;

        // No new files does not mean nothing to do: a leftover from an earlier scan is
        // cleared by the second pass, which needs no new file to match against.
        if (arrived.Count == 0) return AbsorbAlreadyAdded(gone);

        var bySignature = arrived
            .Where(e => e is { FileSizeBytes: > 0, IsBroken: false })
            .GroupBy(e => (e.FileSizeBytes, e.FileTicks))
            .Where(g => g.Count() == 1)
            .ToDictionary(g => g.Key, g => g.Single());

        if (bySignature.Count == 0) return AbsorbAlreadyAdded(gone);

        var claimed = new HashSet<string>(StringComparer.Ordinal);
        var moved = new HashSet<string>(StringComparer.Ordinal);

        foreach (var entry in gone)
        {
            if (entry.FileSizeBytes <= 0) continue;
            if (!bySignature.TryGetValue((entry.FileSizeBytes, entry.FileTicks), out var now)) continue;
            if (!claimed.Add(now.FilePath)) continue;

            Log.Info($"'{Path.GetFileName(entry.FilePath)}' was renamed to " +
                     $"'{Path.GetFileName(now.FilePath)}'; keeping its settings.");

            _byPath.Remove(Normalize(entry.FilePath));

            entry.FilePath = now.FilePath;
            entry.IsMissing = false;

            _byPath[Normalize(entry.FilePath)] = entry;
            moved.Add(entry.Id);
            _dirty = true;
        }

        if (moved.Count > 0)
        {
            arrived.RemoveAll(e => claimed.Contains(e.FilePath));
            gone.RemoveAll(e => moved.Contains(e.Id));
        }

        return moved.Count + AbsorbAlreadyAdded(gone);
    }

    /// <summary>
    /// The same thing, one scan too late.
    ///
    /// A rename that happened before this was understood leaves the library holding both
    /// halves already: the old entry marked missing, and the renamed file sitting beside it
    /// as a separate sound that was added on some earlier scan. Matching a missing entry to
    /// a sound that is present and identical clears the leftover, and hands over the name,
    /// artwork and group it was still holding if the surviving one never got any.
    /// </summary>
    private int AbsorbAlreadyAdded(List<SoundEntry> gone)
    {
        if (gone.Count == 0) return 0;

        // Everything still on disk. The entries being written off on this scan are not, and
        // counting them would let a leftover match itself and stay exactly where it is.
        var writtenOff = gone.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);

        var live = _data.Sounds
            .Where(s => !s.IsMissing && s is { FileSizeBytes: > 0 } && !writtenOff.Contains(s.Id))
            .GroupBy(s => (s.FileSizeBytes, s.FileTicks))
            .Where(g => g.Count() == 1)
            .ToDictionary(g => g.Key, g => g.Single());

        if (live.Count == 0) return 0;

        var kept = new HashSet<string>(StringComparer.Ordinal);

        foreach (var entry in gone)
        {
            if (entry.FileSizeBytes <= 0) continue;
            if (!live.TryGetValue((entry.FileSizeBytes, entry.FileTicks), out var newer)) continue;
            if (ReferenceEquals(newer, entry)) continue;

            // The original is the one that stays, at the file's new path, and the entry
            // that was added for that path is the one that goes. It was the other way round,
            // which kept the name and the artwork and lost everything tied to the sound's
            // identity: the key bound to it, its volume and trim, its play count.
            entry.CustomName ??= newer.CustomName;
            entry.ImagePath ??= newer.ImagePath;
            entry.Emoji ??= newer.Emoji;
            entry.GroupId = newer.GroupId ?? entry.GroupId;

            if (!entry.IsFavorite) entry.IsFavorite = newer.IsFavorite;
            entry.PlayCount += newer.PlayCount;

            foreach (var tag in newer.Tags.Where(t => !entry.Tags.Contains(t)))
            {
                entry.Tags.Add(tag);
            }

            Log.Info($"'{Path.GetFileName(entry.FilePath)}' is already here as " +
                     $"'{Path.GetFileName(newer.FilePath)}'; keeping the original's settings.");

            _byPath.Remove(Normalize(entry.FilePath));
            _data.Sounds.Remove(newer);
            _byId.Remove(newer.Id);

            entry.FilePath = newer.FilePath;
            entry.IsMissing = false;
            _byPath[Normalize(entry.FilePath)] = entry;

            // Anything that had started pointing at the newer one follows it across.
            for (var i = 0; i < _data.History.Count; i++)
            {
                if (_data.History[i] == newer.Id) _data.History[i] = entry.Id;
            }

            foreach (var binding in _settings.Settings.Hotkeys.Where(h => h.SoundId == newer.Id))
            {
                binding.SoundId = entry.Id;
            }

            live.Remove((entry.FileSizeBytes, entry.FileTicks));
            kept.Add(entry.Id);
            _dirty = true;
        }

        if (kept.Count == 0) return 0;

        gone.RemoveAll(e => kept.Contains(e.Id));
        return kept.Count;
    }

    /// <summary>
    /// Whether somebody has done anything to this sound that would be lost with it. One
    /// that has is kept and marked missing when its file goes; one that has not is dropped.
    ///
    /// The list used to stop at the name, the artwork and the group, so a sound whose only
    /// difference was its volume, its trim points or the key bound to it was thrown away —
    /// and came back, if the file did, as a new sound that the key no longer pointed at.
    /// </summary>
    private bool HasUserData(SoundEntry e) =>
        e.HasCustomName || e.IsFavorite || e.PlayCount > 0
        || e.Tags.Count > 0 || e.ImagePath is not null || e.GroupId is not null
        || !string.IsNullOrEmpty(e.Emoji)
        || Math.Abs(e.Volume - 1f) > 0.001f || Math.Abs(e.Speed - 1f) > 0.001f
        || e.Loop || e.Normalize
        || e.FadeInMs != 0 || e.FadeOutMs != 0 || e.TrimStartMs != 0 || e.TrimEndMs != 0
        || _settings.Settings.Hotkeys.Any(h => string.Equals(h.SoundId, e.Id, StringComparison.Ordinal));

    private static string? DeriveFolderTag(string filePath, string rootPath)
    {
        try
        {
            var dir = Path.GetDirectoryName(filePath);
            if (dir is null) return null;
            if (string.Equals(Normalize(dir), Normalize(rootPath), StringComparison.OrdinalIgnoreCase))
                return null;
            return new DirectoryInfo(dir).Name;
        }
        catch { return null; }
    }

    private static bool IsUnder(string path, string root)
    {
        var p = Normalize(path);
        return p.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || p.StartsWith(root + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Recursive enumeration that survives permission errors and reparse-point loops,
    /// which the built-in EnumerateFiles recursion does not.
    /// </summary>
    public static IEnumerable<string> EnumerateAudioFiles(
        string root, bool recursive, HashSet<string> extensions, CancellationToken ct = default)
    {
        var stack = new Stack<string>();
        stack.Push(root);

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dir = stack.Pop();

            string[] files;
            try { files = Directory.GetFiles(dir); }
            catch (Exception ex)
            {
                Log.Debug($"Skipping {dir}: {ex.Message}");
                continue;
            }

            foreach (var file in files)
            {
                if (extensions.Contains(Path.GetExtension(file)))
                    yield return file;
            }

            if (!recursive) continue;

            string[] subs;
            try { subs = Directory.GetDirectories(dir); }
            catch { continue; }

            foreach (var sub in subs)
            {
                try
                {
                    var info = new DirectoryInfo(sub);
                    if (info.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                    if (info.Name.StartsWith('.')) continue;
                }
                catch { continue; }

                stack.Push(sub);
            }
        }
    }

    // -----------------------------------------------------------------------
    // Folder watching
    // -----------------------------------------------------------------------

    public void StartWatching()
    {
        StopWatching();
        if (!_settings.Settings.Library.WatchFolders) return;

        var extensions = new HashSet<string>(
            _settings.Settings.Library.Extensions, StringComparer.OrdinalIgnoreCase);

        foreach (var folder in _settings.Settings.Library.Folders.Where(f => f.Enabled && f.Watch))
        {
            if (!Directory.Exists(folder.Path)) continue;

            try
            {
                var w = new FileSystemWatcher(folder.Path)
                {
                    IncludeSubdirectories = folder.Recursive,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.DirectoryName,
                    InternalBufferSize = 64 * 1024
                };

                void Queue(string path)
                {
                    if (!extensions.Contains(Path.GetExtension(path))) return;
                    _pendingPaths[path] = 0;
                    ScheduleDebounce();
                }

                w.Created += (_, e) => Queue(e.FullPath);
                w.Deleted += (_, e) => Queue(e.FullPath);
                w.Changed += (_, e) => Queue(e.FullPath);
                w.Renamed += (_, e) => { Queue(e.OldFullPath); Queue(e.FullPath); };
                w.Error += (_, e) => Log.Warn($"Watcher error on {folder.Path}: {e.GetException().Message}");

                w.EnableRaisingEvents = true;
                _watchers.Add(w);
            }
            catch (Exception ex)
            {
                Log.Warn($"Could not watch {folder.Path}: {ex.Message}");
            }
        }

        Log.Info($"Watching {_watchers.Count} folder(s).");
    }

    public void StopWatching()
    {
        foreach (var w in _watchers)
        {
            try { w.EnableRaisingEvents = false; w.Dispose(); } catch { /* ignore */ }
        }
        _watchers.Clear();
    }

    /// <summary>
    /// File systems fire bursts of events (a copy can produce a dozen). Collapse them
    /// into one pass that runs 750 ms after things go quiet.
    /// </summary>
    private void ScheduleDebounce()
    {
        // Guarded, because this runs on a pool thread where an escaping exception ends the
        // process rather than being caught anywhere. Saving the library failed here — the
        // folder watcher and a deliberate add both writing at once — and took the whole app
        // down with it. Noticing a file on disk is not worth anybody's session.
        _debounceTimer ??= new System.Threading.Timer(_ =>
        {
            try
            {
                ApplyPending();
            }
            catch (Exception ex)
            {
                Log.Error("Applying watched folder changes failed", ex);
            }
        }, null, Timeout.Infinite, Timeout.Infinite);
        _debounceTimer.Change(750, Timeout.Infinite);
    }

    private void ApplyPending()
    {
        var paths = _pendingPaths.Keys.ToList();
        foreach (var p in paths) _pendingPaths.TryRemove(p, out _);
        if (paths.Count == 0) return;

        // Everything that touches the disk happens first, out here. Reading a file's tags
        // inside the library's lock held up the interface, which wants that lock many times
        // a second, for as long as the reading took.
        var arrived = new List<SoundEntry>();
        var vanished = new List<string>();
        var stillThere = new List<SoundEntry>();

        foreach (var path in paths)
        {
            try
            {
                var key = Normalize(path);

                SoundEntry? known;
                lock (_gate) _byPath.TryGetValue(key, out known);

                if (!File.Exists(path))
                {
                    if (known is not null) vanished.Add(key);
                    continue;
                }

                if (known is not null)
                {
                    if (AudioFileMetadataReader.NeedsRefresh(known)) AudioFileMetadataReader.Populate(known);
                    stillThere.Add(known);
                    continue;
                }

                var entry = new SoundEntry { FilePath = path };
                AudioFileMetadataReader.Populate(entry);
                arrived.Add(entry);
            }
            catch (Exception ex)
            {
                Log.Debug($"Watcher update failed for {path}: {ex.Message}");
            }
        }

        int added, removed, renamed;
        var changed = false;

        lock (_gate)
        {
            var gone = vanished
                .Select(key => _byPath.TryGetValue(key, out var entry) ? entry : null)
                .Where(entry => entry is not null)
                .Select(entry => entry!)
                .ToList();

            // Renaming a file in Explorer arrives here as one path gone and another come,
            // a moment apart. Only the full scan knew to read that as a rename; here it was
            // a loss and a find, and the sound came back as a stranger without its key.
            renamed = TakeBackMoved(gone, arrived);

            // The two halves do not always arrive together. Moving a file between drives is
            // a delete now and a create whenever the copy finishes, so a file turning up is
            // also checked against the sounds that went missing earlier.
            if (arrived.Count > 0)
            {
                var missing = _data.Sounds.Where(e => e.IsMissing).ToList();
                if (missing.Count > 0) renamed += TakeBackMoved(missing, arrived);
            }

            foreach (var entry in arrived)
            {
                var key = Normalize(entry.FilePath);
                if (_byPath.ContainsKey(key)) continue;

                _data.Sounds.Add(entry);
                _byPath[key] = entry;
                _byId[entry.Id] = entry;
            }

            foreach (var entry in stillThere)
            {
                if (!entry.IsMissing) continue;

                entry.IsMissing = false;
                changed = true;
            }

            foreach (var entry in gone)
            {
                if (HasUserData(entry))
                {
                    entry.IsMissing = true;
                }
                else
                {
                    _data.Sounds.Remove(entry);
                    _byPath.Remove(Normalize(entry.FilePath));
                    _byId.Remove(entry.Id);
                }
            }

            added = arrived.Count;
            removed = gone.Count;
            changed |= added > 0 || removed > 0 || renamed > 0;

            if (changed || stillThere.Count > 0) _dirty = true;
        }

        if (!changed) return;

        Log.Info($"Folder watch: +{added} / -{removed}" + (renamed > 0 ? $", {renamed} renamed." : "."));
        Save();
        LibraryChanged?.Invoke(this, EventArgs.Empty);
    }

    // -----------------------------------------------------------------------
    // Mutations
    // -----------------------------------------------------------------------

    /// <summary>Index files that already exist on disk without copying them anywhere.</summary>
    public IReadOnlyList<SoundEntry> AddFiles(IEnumerable<string> paths, string? groupId = null)
    {
        var added = new List<SoundEntry>();

        foreach (var path in paths)
        {
            var key = Normalize(path);
            lock (_gate)
            {
                if (_byPath.ContainsKey(key)) continue;
            }

            var entry = new SoundEntry { FilePath = path, GroupId = groupId };
            AudioFileMetadataReader.Populate(entry);

            lock (_gate)
            {
                if (_byPath.ContainsKey(key)) continue;
                _data.Sounds.Add(entry);
                _byPath[key] = entry;
                _byId[entry.Id] = entry;
                _dirty = true;
            }

            added.Add(entry);
        }

        if (added.Count > 0)
        {
            Save();
            LibraryChanged?.Invoke(this, EventArgs.Empty);
        }

        return added;
    }

    /// <summary>Remove from the library only — the file on disk is untouched.</summary>
    public void RemoveFromLibrary(IEnumerable<SoundEntry> entries)
    {
        var any = false;
        lock (_gate)
        {
            foreach (var e in entries)
            {
                if (!_byId.Remove(e.Id)) continue;
                _byPath.Remove(Normalize(e.FilePath));
                _data.Sounds.Remove(e);
                _data.History.RemoveAll(h => h == e.Id);
                any = true;
            }
            if (any) _dirty = true;
        }

        if (any)
        {
            Save();
            LibraryChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// Rename the underlying file. Only reachable when the user explicitly opts in —
    /// display names never touch the file system.
    /// </summary>
    /// <summary>
    /// Turn a display name into something Windows will actually accept as a file name.
    /// Song titles routinely contain characters a file name cannot ("Who? : Live"), and the
    /// raw Win32 error for those is impenetrable.
    /// </summary>
    public static string MakeSafeFileName(string proposed)
    {
        if (string.IsNullOrWhiteSpace(proposed)) return string.Empty;

        var invalid = Path.GetInvalidFileNameChars();
        var builder = new System.Text.StringBuilder(proposed.Length);

        foreach (var c in proposed)
        {
            builder.Append(invalid.Contains(c) ? ' ' : c);
        }

        // Collapse the gaps left behind, and drop trailing dots and spaces, which Windows
        // silently strips and then fails to find.
        var cleaned = string.Join(' ',
            builder.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries)).TrimEnd('.', ' ');

        // Device names are reserved whatever the extension.
        string[] reserved =
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
        };

        if (reserved.Contains(cleaned, StringComparer.OrdinalIgnoreCase)) cleaned = "_" + cleaned;

        // Leave room for the extension and the folder.
        return cleaned.Length > 200 ? cleaned[..200].TrimEnd('.', ' ') : cleaned;
    }

    public bool RenameFileOnDisk(SoundEntry entry, string newFileNameWithoutExtension, out string? error)
    {
        error = null;
        try
        {
            var dir = Path.GetDirectoryName(entry.FilePath);
            if (dir is null) { error = "Could not resolve the folder."; return false; }

            if (!File.Exists(entry.FilePath))
            {
                error = "The original file is no longer there.";
                return false;
            }

            var safe = MakeSafeFileName(newFileNameWithoutExtension);
            if (safe.Length == 0)
            {
                error = "That name has no characters Windows can use in a file name.";
                return false;
            }

            var ext = Path.GetExtension(entry.FilePath);
            var target = Path.Combine(dir, safe + ext);

            // Already called that: nothing to do, and certainly not an error.
            if (string.Equals(target, entry.FilePath, StringComparison.OrdinalIgnoreCase))
            {
                // Unless only the capitalisation differs, which is a real rename on a
                // case-insensitive file system and needs a bounce through a temp name.
                if (string.Equals(target, entry.FilePath, StringComparison.Ordinal)) return true;

                var interim = Path.Combine(dir, $"{safe}.{Guid.NewGuid():N}{ext}");
                File.Move(entry.FilePath, interim);
                File.Move(interim, target);

                lock (_gate)
                {
                    _byPath.Remove(Normalize(entry.FilePath));
                    entry.FilePath = target;
                    _byPath[Normalize(target)] = entry;
                    _dirty = true;
                }

                Save();
                LibraryChanged?.Invoke(this, EventArgs.Empty);
                return true;
            }

            if (File.Exists(target)) { error = "A file with that name already exists."; return false; }

            File.Move(entry.FilePath, target);

            lock (_gate)
            {
                _byPath.Remove(Normalize(entry.FilePath));
                entry.FilePath = target;
                _byPath[Normalize(target)] = entry;
                _dirty = true;
            }

            Save();
            LibraryChanged?.Invoke(this, EventArgs.Empty);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public void RecordPlayed(SoundEntry entry)
    {
        lock (_gate)
        {
            entry.PlayCount++;
            entry.LastPlayedUtc = DateTime.UtcNow;

            if (_settings.Settings.Playback.RememberHistory)
            {
                _data.History.RemoveAll(h => h == entry.Id);
                _data.History.Insert(0, entry.Id);
                var limit = Math.Max(1, _settings.Settings.Playback.HistoryLimit);
                if (_data.History.Count > limit)
                    _data.History.RemoveRange(limit, _data.History.Count - limit);
            }

            _dirty = true;
        }
    }

    public void ClearHistory()
    {
        lock (_gate)
        {
            _data.History.Clear();
            _dirty = true;
        }
        Save();
        LibraryChanged?.Invoke(this, EventArgs.Empty);
    }

    public void NotifyChanged()
    {
        MarkDirty();
        LibraryChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Record that a sound's own settings changed, without telling the UI to rebuild its
    /// list. Volume, speed, fades and the like affect nothing about which sounds are shown
    /// or in what order, and a slider drag fires this on every mouse move — re-filtering
    /// the whole library each time is what made those sliders crawl.
    /// </summary>
    public void MarkMetadataDirty() => MarkDirty();

    // ---- groups -----------------------------------------------------------

    /// <summary>
    /// Make a group. When <paramref name="insideFolder"/> is given, a folder of the same name
    /// is created inside it and the group is tied to it, so anything added to the group has
    /// somewhere obvious to go.
    /// </summary>
    public SoundGroup CreateGroup(string name, string? parentId = null, string? insideFolder = null)
    {
        var group = new SoundGroup { Name = name, ParentId = parentId };

        if (!string.IsNullOrWhiteSpace(insideFolder))
        {
            var folder = Path.Combine(insideFolder, MakeSafeFileName(name));

            try
            {
                // An existing folder of that name is used as it is rather than refused:
                // making a group for a folder already there is a perfectly ordinary thing
                // to want, and is exactly what the subfolder grouping does.
                Directory.CreateDirectory(folder);
                group.FolderPath = folder;

                Log.Info($"Group '{name}' is backed by {folder}.");
            }
            catch (Exception ex)
            {
                // A group without a folder still works; only the destination is guessed.
                Log.Warn($"Could not make a folder for the group '{name}': {ex.Message}");
            }
        }

        lock (_gate)
        {
            group.SortOrder = _data.Groups.Count;
            _data.Groups.Add(group);
            _dirty = true;
        }

        Save();
        LibraryChanged?.Invoke(this, EventArgs.Empty);
        return group;
    }

    /// <summary>
    /// The folder a group is backed by, walking up to its parents when it has none of its
    /// own — a group made before folders existed still sits under one.
    /// </summary>
    public string? FolderForGroup(string? groupId)
    {
        if (groupId is null) return null;

        lock (_gate)
        {
            // Bounded rather than while(true): a corrupt file could describe a group that is
            // its own ancestor, and this must not become an infinite loop.
            for (var depth = 0; depth < 32 && groupId is not null; depth++)
            {
                var group = _data.Groups.FirstOrDefault(g => g.Id == groupId);
                if (group is null) return null;

                if (!string.IsNullOrWhiteSpace(group.FolderPath)) return group.FolderPath;
                groupId = group.ParentId;
            }
        }

        return null;
    }

    public void RenameGroup(SoundGroup group, string name)
    {
        group.Name = name;
        MarkDirty();
        Save();
        LibraryChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Delete a group. Child groups are re-parented to the deleted group's parent and
    /// member sounds fall back to "Ungrouped" — nothing is removed from the library.
    /// </summary>
    public void DeleteGroup(SoundGroup group)
    {
        lock (_gate)
        {
            foreach (var child in _data.Groups.Where(g => g.ParentId == group.Id))
                child.ParentId = group.ParentId;

            foreach (var s in _data.Sounds.Where(s => s.GroupId == group.Id))
                s.GroupId = group.ParentId;

            _data.Groups.Remove(group);
            _dirty = true;
        }
        Save();
        LibraryChanged?.Invoke(this, EventArgs.Empty);
    }

    public SoundGroup? GetGroup(string? id)
    {
        if (id is null) return null;
        lock (_gate) return _data.Groups.FirstOrDefault(g => g.Id == id);
    }

    public void AssignGroup(IEnumerable<SoundEntry> entries, string? groupId)
    {
        foreach (var e in entries) e.GroupId = groupId;
        MarkDirty();
        Save();
        LibraryChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>All descendant group ids of <paramref name="groupId"/>, including itself.</summary>
    public HashSet<string> GetGroupTree(string groupId)
    {
        var result = new HashSet<string>(StringComparer.Ordinal) { groupId };
        lock (_gate)
        {
            bool grew;
            do
            {
                grew = false;
                foreach (var g in _data.Groups)
                {
                    if (g.ParentId is not null && result.Contains(g.ParentId) && result.Add(g.Id))
                        grew = true;
                }
            } while (grew);
        }
        return result;
    }

    // ---- diagnostics ------------------------------------------------------

    public IReadOnlyList<SoundEntry> FindMissing()
    {
        lock (_gate) return _data.Sounds.Where(s => s.IsMissing).ToArray();
    }

    public IReadOnlyList<SoundEntry> FindBroken()
    {
        lock (_gate) return _data.Sounds.Where(s => s.IsBroken && !s.IsMissing).ToArray();
    }

    /// <summary>
    /// Groups of entries that look like the same audio: identical file size and duration.
    /// Cheap enough to run over a huge library, and accurate in practice for duplicates
    /// produced by copying files around.
    /// </summary>
    public IReadOnlyList<IReadOnlyList<SoundEntry>> FindDuplicates()
    {
        lock (_gate)
        {
            return _data.Sounds
                .Where(s => !s.IsMissing && s.FileSizeBytes > 0 && s.DurationSeconds > 0)
                .GroupBy(s => (s.FileSizeBytes, Math.Round(s.DurationSeconds, 2)))
                .Where(g => g.Count() > 1)
                .Select(g => (IReadOnlyList<SoundEntry>)g.ToArray())
                .ToArray();
        }
    }

    /// <summary>
    /// Re-check missing entries and clear the flag for any file that came back
    /// (a reconnected drive, a restored folder).
    /// </summary>
    public int RepairMissing()
    {
        var repaired = 0;
        lock (_gate)
        {
            foreach (var s in _data.Sounds.Where(s => s.IsMissing).ToList())
            {
                if (!File.Exists(s.FilePath)) continue;
                s.IsMissing = false;
                AudioFileMetadataReader.Populate(s);
                repaired++;
            }
            if (repaired > 0) _dirty = true;
        }

        if (repaired > 0)
        {
            Save();
            LibraryChanged?.Invoke(this, EventArgs.Empty);
        }
        return repaired;
    }

    /// <summary>Replace the whole dataset (used by backup restore).</summary>
    public void ReplaceAll(LibraryData data)
    {
        lock (_gate)
        {
            _data = data;
            RebuildIndexes();
            _dirty = true;
        }
        Save();
        LibraryChanged?.Invoke(this, EventArgs.Empty);
    }

    public LibraryData Snapshot()
    {
        lock (_gate)
        {
            return new LibraryData
            {
                SchemaVersion = _data.SchemaVersion,
                Sounds = _data.Sounds.Select(s => s.Clone()).ToList(),
                Groups = _data.Groups.ToList(),
                History = _data.History.ToList(),
                LastScanUtc = _data.LastScanUtc
            };
        }
    }

    public void Dispose()
    {
        StopWatching();
        _debounceTimer?.Dispose();
        SaveIfDirty();
    }
}
