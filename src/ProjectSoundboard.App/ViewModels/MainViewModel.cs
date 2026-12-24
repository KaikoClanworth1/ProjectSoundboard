using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ProjectSoundboard.App.Services;
using ProjectSoundboard.Audio;
using ProjectSoundboard.Audio.Playback;
using ProjectSoundboard.Core.Library;
using ProjectSoundboard.Core.Models;
using ProjectSoundboard.Core.Storage;

namespace ProjectSoundboard.App.ViewModels;

public enum NavPage
{
    Library,
    Audio,
    Microphone,
    Hotkeys,
    Settings
}

/// <summary>
/// The shell view model: navigation, library browsing and search, the transport bar, and
/// everything the status strip reports.
/// </summary>
public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly AppServices _services;
    private readonly Dictionary<string, SoundViewModel> _viewModelCache = new(StringComparer.Ordinal);
    private readonly DispatcherTimer _searchDebounce;
    private readonly DispatcherTimer _meterTimer;
    private readonly DispatcherTimer _audioWatch;
    private readonly Random _random = new();

    private CancellationTokenSource? _scanCts;
    private bool _suppressSearch;
    private bool _disposed;

    public MainViewModel(AppServices services)
    {
        _services = services;

        Audio = new AudioSettingsViewModel(services) { Reroute = ReroutePlayback };
        Microphone = new MicrophoneViewModel(services);
        Hotkeys = new HotkeysViewModel(services);
        Settings = new SettingsViewModel(services, this);
        Properties = new PropertiesViewModel(services, this);

        _viewMode = services.Settings.Settings.Appearance.ViewMode;
        _tileSize = services.Settings.Settings.Appearance.GridTileSize;
        _showProperties = services.Settings.Settings.Appearance.ShowPropertiesPanel;
        _masterVolume = services.Settings.Settings.Audio.MasterVolume;

        // Assigning the field sets the slider without telling the audio anything, which leaves
        // two separate paths reading the same saved number and no guarantee they agree. Any
        // disagreement shows up as a slider sitting at the right place while the sound is at
        // the wrong one, until it is nudged. Pushing it through the same call the slider makes
        // means the volume being shown is the volume being applied, from the first second.
        services.Engine.SetMasterVolume(_masterVolume);

        // Typing should feel instant but not re-filter 20,000 items on every keystroke.
        _searchDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(140) };
        _searchDebounce.Tick += (_, _) =>
        {
            _searchDebounce.Stop();
            RefreshResults();
            RequestScrollToTop();
        };

        _meterTimer = new DispatcherTimer { Interval = LiveEvery };
        _meterTimer.Tick += (_, _) => UpdateLiveState();
        _meterTimer.Start();

        services.Library.LibraryChanged += OnLibraryChanged;
        services.Library.ScanProgressChanged += OnScanProgress;
        services.Engine.PlaybackChanged += OnPlaybackChanged;
        services.Engine.PlaybackFailed += OnPlaybackFailed;
        services.Devices.DevicesChanged += OnDevicesChanged;

        // Once a second, and sooner when something is known to have happened.
        _audioWatch = new DispatcherTimer { Interval = AudioWatchEvery };
        _audioWatch.Tick += (_, _) => WatchAudio();
        _audioWatch.Start();

        services.Supervisor.LookNow += OnAudioLookNow;

        RefreshCableBranding();
        BuildTree();
        RefreshResults();

        _ = InitialScanAsync();
    }

    public AudioSettingsViewModel Audio { get; }
    public MicrophoneViewModel Microphone { get; }
    public HotkeysViewModel Hotkeys { get; }
    public SettingsViewModel Settings { get; }
    public PropertiesViewModel Properties { get; }

    public AppServices Services => _services;

    /// <summary>Shown next to the title, so a bug report always carries a version with it.</summary>
    public string VersionText => "v" + UpdateService.CurrentVersion.ToString(3);

    // -----------------------------------------------------------------------
    // Navigation
    // -----------------------------------------------------------------------

    [ObservableProperty]
    private NavPage _currentPage = NavPage.Library;

    [RelayCommand]
    private void Navigate(string page)
    {
        if (Enum.TryParse<NavPage>(page, true, out var target)) CurrentPage = target;
    }

    // -----------------------------------------------------------------------
    // Library browsing
    // -----------------------------------------------------------------------

    public ObservableCollection<LibraryNode> Nodes { get; } = new();
    public ObservableCollection<SoundViewModel> Results { get; } = new();
    public ObservableCollection<string> RecentSearches { get; } = new();

    public IReadOnlyList<SortMode> SortModes { get; } = Enum.GetValues<SortMode>();

    /// <summary>The recent-search chips only earn their space once there is history to show.</summary>
    public bool ShowRecentSearches =>
        _services.Settings.Settings.Search.RememberRecentSearches
        && RecentSearches.Count > 0
        && string.IsNullOrEmpty(SearchText);

    public bool ShowEmptyState => ResultCount == 0;

    public string EmptyStateTitle => IsEmptyLibrary
        ? "Your library is empty"
        : !string.IsNullOrWhiteSpace(SearchText)
            ? "Nothing matched that search"
            : "Nothing here yet";

    public string EmptyStateMessage => IsEmptyLibrary
        ? "Point Project Soundboard at a folder of audio files, or just drag files onto this window."
        : !string.IsNullOrWhiteSpace(SearchText)
            ? "Try a shorter search, or check the spelling. Fuzzy matching is on by default."
            : "This group has no sounds in it. Drag sounds onto it in the sidebar to move them here.";

    [ObservableProperty]
    private LibraryNode? _selectedNode;

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private SoundViewModel? _selectedSound;

    [ObservableProperty]
    private LibraryViewMode _viewMode;

    [ObservableProperty]
    private double _tileSize;

    [ObservableProperty]
    private SortMode _sortMode = SortMode.Name;

    [ObservableProperty]
    private bool _showProperties;

    [ObservableProperty]
    private string _breadcrumb = "All sounds";

    [ObservableProperty]
    private int _resultCount;

    [ObservableProperty]
    private bool _isEmptyLibrary;

    /// <summary>
    /// Raised only when the *query* changes, so the list should genuinely start from the
    /// top. Editing a sound refreshes the same list in place and must keep your position.
    /// </summary>
    public event EventHandler? ScrollToTopRequested;

    private void RequestScrollToTop() => ScrollToTopRequested?.Invoke(this, EventArgs.Empty);

    partial void OnSearchTextChanged(string value)
    {
        if (_suppressSearch) return;
        _searchDebounce.Stop();
        _searchDebounce.Start();
    }

    partial void OnSelectedNodeChanged(LibraryNode? value)
    {
        Breadcrumb = BuildBreadcrumb(value);
        RefreshResults();
        RequestScrollToTop();
    }

    partial void OnSortModeChanged(SortMode value)
    {
        RefreshResults();
        RequestScrollToTop();
    }

    partial void OnSelectedSoundChanged(SoundViewModel? oldValue, SoundViewModel? newValue)
    {
        if (oldValue is not null) oldValue.IsSelected = false;
        if (newValue is not null) newValue.IsSelected = true;
        Properties.Load(newValue);
        RefreshLoopState();
    }

    partial void OnViewModeChanged(LibraryViewMode value)
    {
        _services.Settings.Settings.Appearance.ViewMode = value;
        _services.Settings.MarkDirty();
    }

    partial void OnTileSizeChanged(double value)
    {
        _services.Settings.Settings.Appearance.GridTileSize = value;
        _services.Settings.MarkDirty();
    }

    partial void OnShowPropertiesChanged(bool value)
    {
        _services.Settings.Settings.Appearance.ShowPropertiesPanel = value;
        _services.Settings.MarkDirty();
    }

    private string BuildBreadcrumb(LibraryNode? node)
    {
        if (node is null) return "All sounds";
        if (node.Kind != LibraryNodeKind.Group) return node.Name;

        var parts = new List<string>();
        var group = node.Group;

        while (group is not null)
        {
            parts.Insert(0, group.Name);
            group = group.ParentId is null ? null : _services.Library.GetGroup(group.ParentId);
        }

        parts.Insert(0, "Library");
        return string.Join("  ›  ", parts);
    }

    /// <summary>Rebuild the sidebar from the current groups.</summary>
    public void BuildTree()
    {
        var previousId = SelectedNode?.GroupId;
        var previousKind = SelectedNode?.Kind ?? LibraryNodeKind.AllSounds;

        Nodes.Clear();

        Nodes.Add(new LibraryNode(LibraryNodeKind.AllSounds, "All sounds", ""));
        Nodes.Add(new LibraryNode(LibraryNodeKind.Favorites, "Favorites", ""));
        Nodes.Add(new LibraryNode(LibraryNodeKind.RecentlyPlayed, "Recently played", ""));
        Nodes.Add(new LibraryNode(LibraryNodeKind.MostPlayed, "Most played", ""));
        Nodes.Add(new LibraryNode(LibraryNodeKind.RecentlyAdded, "Recently added", ""));

        var groups = _services.Library.Groups;
        var byParent = groups.GroupBy(g => g.ParentId ?? string.Empty)
            .ToDictionary(g => g.Key, g => g.OrderBy(x => x.SortOrder).ToList());

        void AddChildren(LibraryNode parent, string parentId)
        {
            if (!byParent.TryGetValue(parentId, out var children)) return;

            foreach (var group in children)
            {
                var node = new LibraryNode(LibraryNodeKind.Group, group.Name, "", group);
                parent.Children.Add(node);
                AddChildren(node, group.Id);
            }
        }

        if (byParent.TryGetValue(string.Empty, out var roots))
        {
            foreach (var group in roots)
            {
                var node = new LibraryNode(LibraryNodeKind.Group, group.Name, "", group);
                AddChildren(node, group.Id);
                Nodes.Add(node);
            }
        }

        var problems = _services.Library.FindMissing().Count + _services.Library.FindBroken().Count;
        if (problems > 0)
        {
            Nodes.Add(new LibraryNode(LibraryNodeKind.Problems, "Needs attention", "")
            {
                Count = problems
            });
        }

        UpdateNodeCounts();

        SelectedNode = previousId is not null
            ? FindNode(Nodes, n => n.GroupId == previousId) ?? Nodes[0]
            : FindNode(Nodes, n => n.Kind == previousKind) ?? Nodes[0];
    }

    private static LibraryNode? FindNode(IEnumerable<LibraryNode> nodes, Func<LibraryNode, bool> predicate)
    {
        foreach (var node in nodes)
        {
            if (predicate(node)) return node;
            var hit = FindNode(node.Children, predicate);
            if (hit is not null) return hit;
        }
        return null;
    }

    private void UpdateNodeCounts()
    {
        var sounds = _services.Library.Sounds;

        foreach (var node in Flatten(Nodes))
        {
            node.Count = node.Kind switch
            {
                LibraryNodeKind.AllSounds => sounds.Count,
                LibraryNodeKind.Favorites => sounds.Count(s => s.IsFavorite),
                LibraryNodeKind.RecentlyPlayed => sounds.Count(s => s.LastPlayedUtc is not null),
                LibraryNodeKind.MostPlayed => sounds.Count(s => s.PlayCount > 0),
                LibraryNodeKind.RecentlyAdded => Math.Min(sounds.Count, 100),
                LibraryNodeKind.Problems => sounds.Count(s => s.IsMissing || s.IsBroken),
                LibraryNodeKind.Group when node.GroupId is not null => CountIn(node.GroupId),
                _ => 0
            };
        }

        // The group's family is worked out once per group, not once per sound per group.
        // Asking for it inside the count took the library's lock and built a new set for
        // every sound in the library, for every group in the sidebar — seventeen thousand
        // times here, and the best part of a million for a library of twenty thousand.
        int CountIn(string groupId)
        {
            var family = _services.Library.GetGroupTree(groupId);
            return sounds.Count(s => s.GroupId is not null && family.Contains(s.GroupId));
        }
    }

    private static IEnumerable<LibraryNode> Flatten(IEnumerable<LibraryNode> nodes)
    {
        foreach (var node in nodes)
        {
            yield return node;
            foreach (var child in Flatten(node.Children)) yield return child;
        }
    }

    /// <summary>
    /// Raised either side of a results rebuild. The view uses them to hold the scroll
    /// position: rebuilding empties the collection first, and an empty list has no extent
    /// to scroll within, so the offset would otherwise be clamped away to zero.
    /// </summary>
    public event EventHandler? ResultsRefreshing;

    public event EventHandler? ResultsRefreshed;

    /// <summary>Re-run the current filter and repopulate the results list.</summary>
    public void RefreshResults()
    {
        ResultsRefreshing?.Invoke(this, EventArgs.Empty);

        var node = SelectedNode;

        var query = new SearchQuery
        {
            Text = SearchText,
            Sort = SortMode,
            GroupId = node?.Kind == LibraryNodeKind.Group ? node.GroupId : null,
            FavoritesOnly = node?.Kind == LibraryNodeKind.Favorites,
            MissingOnly = node?.Kind == LibraryNodeKind.Problems
        };

        if (node?.Kind == LibraryNodeKind.RecentlyPlayed) query.Sort = SortMode.RecentlyPlayed;
        else if (node?.Kind == LibraryNodeKind.MostPlayed) query.Sort = SortMode.MostPlayed;
        else if (node?.Kind == LibraryNodeKind.RecentlyAdded) query.Sort = SortMode.RecentlyAdded;

        var matches = _services.Search.Execute(query);

        if (node?.Kind == LibraryNodeKind.RecentlyPlayed)
            matches = matches.Where(s => s.LastPlayedUtc is not null).ToArray();
        else if (node?.Kind == LibraryNodeKind.MostPlayed)
            matches = matches.Where(s => s.PlayCount > 0).ToArray();
        else if (node?.Kind == LibraryNodeKind.RecentlyAdded)
            matches = matches.Take(100).ToArray();

        var previousSelection = SelectedSound?.Id;

        Results.Clear();
        foreach (var entry in matches) Results.Add(GetOrCreate(entry));

        ResultCount = Results.Count;
        IsEmptyLibrary = _services.Library.Count == 0;

        if (previousSelection is not null)
        {
            var restored = Results.FirstOrDefault(r => r.Id == previousSelection);
            if (restored is not null) SelectedSound = restored;
        }

        SyncPlayingState();

        if (!string.IsNullOrWhiteSpace(SearchText))
        {
            _services.Search.RememberSearch(SearchText);
            SyncRecentSearches();
        }

        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(ShowRecentSearches));
        OnPropertyChanged(nameof(EmptyStateTitle));
        OnPropertyChanged(nameof(EmptyStateMessage));

        ResultsRefreshed?.Invoke(this, EventArgs.Empty);
    }

    private void SyncRecentSearches()
    {
        RecentSearches.Clear();
        foreach (var s in _services.Settings.Settings.Search.RecentSearches) RecentSearches.Add(s);
        OnPropertyChanged(nameof(ShowRecentSearches));
    }

    private SoundViewModel GetOrCreate(SoundEntry entry)
    {
        // The same sound, and the same object. Restoring a backup replaces every entry
        // with a new one carrying the same id, and a wrapper still holding the old one
        // would go on showing it — and writing renames, favourites and volumes into an
        // entry that is no longer part of the library and will never be saved.
        if (_viewModelCache.TryGetValue(entry.Id, out var existing) && ReferenceEquals(existing.Entry, entry))
        {
            existing.GroupName = _services.Library.GetGroup(entry.GroupId)?.Name;
            return existing;
        }

        var vm = new SoundViewModel(entry, _services.Images,
            _services.Library.GetGroup(entry.GroupId)?.Name);

        _viewModelCache[entry.Id] = vm;
        return vm;
    }

    /// <summary>Look up the wrapper for an entry, creating it if the tile is off screen.</summary>
    public SoundViewModel? FindViewModel(string soundId)
    {
        if (_viewModelCache.TryGetValue(soundId, out var vm)) return vm;
        var entry = _services.Library.GetById(soundId);
        return entry is null ? null : GetOrCreate(entry);
    }

    // -----------------------------------------------------------------------
    // Scanning
    // -----------------------------------------------------------------------

    [ObservableProperty]
    private bool _isScanning;

    [ObservableProperty]
    private string? _scanStatus;

    [ObservableProperty]
    private string _statusMessage = "Ready";

    private async Task InitialScanAsync()
    {
        if (_services.Settings.Settings.Library.Folders.Count == 0) return;

        // Watching does not depend on scanning. With the scan on start switched off the
        // folders were only ever watched by accident — the settings page loading its own
        // "watch folders" switch counted as somebody turning it on.
        if (!_services.Settings.Settings.Library.ScanOnStartup)
        {
            _services.Library.StartWatching();
            return;
        }

        await RescanAsync();

        _services.Library.StartWatching();
        await _services.Engine.PreloadAsync(_services.Library.Sounds);
    }

    [RelayCommand]
    public async Task RescanAsync()
    {
        _scanCts?.Cancel();

        var earlier = _scanTask;
        var mine = _scanCts = new CancellationTokenSource();

        IsScanning = true;
        _scanTask = Run();
        await _scanTask;

        async Task Run()
        {
            // Wait for the one that was just cancelled to actually stop. A scan refuses to
            // start while another is running, so asking straight away cancelled the first
            // and started nothing: adding a folder, or pressing F5, while the scan at start
            // was still going left that folder unscanned.
            if (earlier is not null)
            {
                try { await earlier; }
                catch { /* it was cancelled; that is what was asked for */ }
            }

            try
            {
                await _services.Library.ScanAsync(mine.Token);
            }
            finally
            {
                // Only the latest one gets to say scanning has finished.
                if (ReferenceEquals(_scanCts, mine))
                {
                    IsScanning = false;
                    ScanStatus = null;
                }
            }
        }
    }

    private Task? _scanTask;

    private void OnScanProgress(object? sender, ScanProgress e)
    {
        Dispatch(() =>
        {
            if (e.IsComplete)
            {
                ScanStatus = null;
                StatusMessage = $"{_services.Library.Count:N0} sounds  ·  " +
                                $"{e.Added} added, {e.Removed} removed";
                return;
            }

            ScanStatus = e.CurrentFolder is not null
                ? $"Scanning {Path.GetFileName(e.CurrentFolder.TrimEnd('\\'))}…"
                : $"Indexing {e.Processed:N0} of {e.Discovered:N0}…";
        });
    }

    private void OnLibraryChanged(object? sender, EventArgs e)
    {
        Dispatch(() =>
        {
            BuildTree();
            RefreshResults();
        });
    }

    private static readonly TimeSpan AudioWatchEvery = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan AudioWatchSoon = TimeSpan.FromMilliseconds(400);

    /// <summary>
    /// A device dropped out or Windows changed the list. Comes from an audio or system
    /// thread, so all it does is bring the next look forward.
    /// </summary>
    private void OnAudioLookNow(object? sender, EventArgs e) => Dispatch(() =>
    {
        if (_disposed) return;

        _audioWatch.Stop();
        _audioWatch.Interval = AudioWatchSoon;
        _audioWatch.Start();
    });

    /// <summary>
    /// Check the outputs and the microphone are what the settings ask for, and reopen what
    /// is not. Whatever is playing is carried across, the same way it is for a preset.
    /// </summary>
    private async void WatchAudio()
    {
        if (_disposed || _reopening) return;

        if (_audioWatch.Interval != AudioWatchEvery) _audioWatch.Interval = AudioWatchEvery;

        try
        {
            var supervisor = _services.Supervisor;
            var health = supervisor.Look();

            if (health == AudioHealth.Due)
            {
                // Reopened away from the interface. Opening a device that is half way
                // through reconnecting can take seconds, and this happens by itself, while
                // somebody is in the middle of something else — nothing they did should
                // freeze because a headset blinked.
                _reopening = true;

                var move = BeginReroute();

                try
                {
                    await Task.Run(_services.HealAudio);
                }
                catch (Exception ex)
                {
                    Log.Warn($"Reopening the audio devices failed: {ex.Message}");
                }

                if (_disposed) return;

                CompleteReroute(move);
                health = supervisor.Reopened();
            }

            if (health is AudioHealth.Healthy or AudioHealth.Waiting) return;

            Audio.RefreshAfterRecovery();
            Microphone.RefreshDevices();
            RefreshCableBranding();

            // Said on the first failure and on recovery. While it keeps failing it is
            // retried quietly: the same line every few seconds is not information.
            if (health == AudioHealth.Recovered) StatusMessage = DescribeOutputs();
            else if (supervisor.Failures == 1) StatusMessage = DescribeOutputs();

            // Shuffle was left with nothing to play on. There is something now.
            if (health == AudioHealth.Recovered && _shuffleWaitingForOutput && ShuffleEnabled &&
                _services.Engine.HasRunningOutput && !_services.Engine.IsAnythingPlaying)
            {
                AdvanceShuffle();
            }
        }
        catch (Exception ex)
        {
            // Nothing above should throw, and this is a timer on the interface thread: if
            // something did, it would end the app over a device nobody was even using.
            Log.Error("Watching the audio devices failed", ex);
        }
        finally
        {
            _reopening = false;
        }
    }

    /// <summary>A reopen is under way on another thread; looking again now would start a second.</summary>
    private bool _reopening;

    /// <summary>What the outputs ended up doing, in terms of the devices somebody chose.</summary>
    private string DescribeOutputs()
    {
        var audio = _services.Settings.Settings.Audio;
        var engine = _services.Engine;

        var parts = new List<string>();

        Describe(engine.MonitorBus, audio.MonitorEnabled, audio.MonitorDeviceId);
        Describe(engine.VirtualMicBus, audio.VirtualMicEnabled, audio.VirtualMicDeviceId);

        var mic = _services.Microphone;
        if (_services.Settings.Settings.Microphone.PassthroughEnabled && !mic.IsRunning && mic.LastError is { } micError)
            parts.Add($"Microphone: {micError}");

        return parts.Count == 0 ? "Audio devices are connected." : string.Join("  ", parts);

        void Describe(OutputBus bus, bool enabled, string? wantedId)
        {
            if (!enabled) return;

            if (!bus.IsRunning)
            {
                parts.Add($"{bus.Name}: {bus.LastError ?? "no device available."} Trying again…");
                return;
            }

            // Running, but on a stand-in because the chosen device is away.
            if (!string.IsNullOrWhiteSpace(wantedId) && bus.DeviceId != wantedId)
            {
                var wanted = _services.Devices.NameOf(wantedId) ?? "The chosen device";
                parts.Add($"'{wanted}' is not available — playing through '{bus.DeviceName}' until it is back.");
                return;
            }

            parts.Add($"{bus.Name} connected to '{bus.DeviceName}'.");
        }
    }

    private void OnDevicesChanged(object? sender, EventArgs e)
    {
        Dispatch(() =>
        {
            Audio.RefreshDevices();
            Microphone.RefreshDevices();
            RefreshCableBranding();

            if (_services.Settings.Settings.Notifications.NotifyOnDeviceChange)
                StatusMessage = "Audio devices changed.";
        });
    }

    // -----------------------------------------------------------------------
    // Playback
    // -----------------------------------------------------------------------

    [ObservableProperty]
    private float _masterVolume;

    [ObservableProperty]
    private bool _soundboardMuted;

    [ObservableProperty]
    private int _playingCount;

    partial void OnMasterVolumeChanged(float value)
    {
        _services.Engine.SetMasterVolume(value);
        _services.Settings.MarkDirty();
    }

    /// <summary>
    /// "Only one sound at a time" — a plain toggle over the playback mode, so the common
    /// choice does not need a trip into a settings dropdown. Settings owns the underlying
    /// value; this is a view onto it, which keeps the two screens from disagreeing.
    /// </summary>
    public bool AutoStopPrevious
    {
        get => Settings.PlaybackMode == PlaybackMode.Solo;
        set => Settings.PlaybackMode = value ? PlaybackMode.Solo : PlaybackMode.Overlap;
    }

    /// <summary>Called by the settings page when the playback mode changes there.</summary>
    public void NotifyPlaybackModeChanged() => OnPropertyChanged(nameof(AutoStopPrevious));

    [RelayCommand]
    private void ToggleAutoStopPrevious() => AutoStopPrevious = !AutoStopPrevious;

    partial void OnSoundboardMutedChanged(bool value) => _services.Engine.SetSoundboardMuted(value);

    /// <summary>
    /// Cuts the whole feed to the virtual microphone — your voice and the soundboard both.
    /// You still hear the sounds yourself; the call hears nothing.
    /// </summary>
    [ObservableProperty]
    private bool _virtualMicMuted;

    partial void OnVirtualMicMutedChanged(bool value) => _services.Engine.SetVirtualMicMuted(value);

    [RelayCommand]
    private void ToggleVirtualMicMute() => VirtualMicMuted = !VirtualMicMuted;

    [RelayCommand]
    public void Play(SoundViewModel? sound)
    {
        var handle = PlayCore(sound);
        if (handle is null || sound is null) return;

        // Picking a sound by hand while shuffle is on makes *that* the sound shuffle is on,
        // and it carries on from there when the sound ends. Without this the sound shuffle
        // had been playing stops, its completion fires an advance, and the shuffle promptly
        // talks over the sound that was just chosen.
        if (ShuffleEnabled) AdoptShuffleHandle(handle, sound.Id);
    }

    /// <summary>Play, handing back the handle — shuffle needs to follow that exact sound.</summary>
    private PlaybackHandle? PlayCore(SoundViewModel? sound)
    {
        if (sound is null) return null;

        if (sound.IsMissing)
        {
            StatusMessage = $"'{sound.DisplayName}' is missing from disk.";
            return null;
        }

        var handle = _services.Engine.Play(sound.Entry);
        if (handle is null) return null;

        _services.Library.RecordPlayed(sound.Entry);
        sound.NotifyPlayed();
        SyncPlayingState();
        return handle;
    }

    // -----------------------------------------------------------------------
    // Per-sound keybinds
    // -----------------------------------------------------------------------

    /// <summary>The binding that plays <paramref name="soundId"/>, if it has one.</summary>
    public HotkeyBinding? HotkeyFor(string soundId) =>
        _services.Settings.Settings.Hotkeys.FirstOrDefault(
            b => b.Action == HotkeyAction.PlaySound &&
                 string.Equals(b.SoundId, soundId, StringComparison.Ordinal));

    /// <summary>Printable keybind for a sound, or null when it has none.</summary>
    public string? HotkeyTextFor(string soundId)
    {
        var binding = HotkeyFor(soundId);
        return binding is { VirtualKey: not 0 } ? binding.ToString() : null;
    }

    /// <summary>
    /// Ask for a key and put it on this sound. Assigning from the sound itself is the way
    /// round anyone actually wants — the hotkeys page is for looking them all up afterwards.
    /// </summary>
    [RelayCommand]
    public void SetSoundHotkey(SoundViewModel? sound)
    {
        if (sound is null) return;
        if (!Hotkeys.AssignTo(sound.Id, sound.DisplayName)) return;

        StatusMessage = Hotkeys.StatusText;

        // The details panel shows this too, so keep it honest.
        Properties.RefreshHotkey();
        sound.RefreshAll();
    }

    [RelayCommand]
    private void StopSound(SoundViewModel? sound)
    {
        if (sound is null) return;
        _services.Engine.StopSound(sound.Id);
    }

    [RelayCommand]
    private void StopAll()
    {
        // Stop all has to mean stop. Leaving shuffle running would start the next sound the
        // instant this one goes quiet, which reads as the button not working.
        ShuffleEnabled = false;
        _services.Engine.StopAll();
    }

    [RelayCommand]
    private void TogglePause() => _services.Engine.TogglePauseAll();

    /// <summary>
    /// What Space does: pause or resume whatever is playing, or play the selected sound when
    /// nothing is. The same as a media player, which is what a finger on the space bar expects.
    /// </summary>
    public void PlayOrPause()
    {
        if (_services.Engine.IsAnythingPlaying)
        {
            TogglePause();
            return;
        }

        if (SelectedSound is { } selected) Play(selected);
    }

    /// <summary>
    /// Change the outputs — applying a preset — and bring whatever is playing along.
    ///
    /// Shuffle is following one particular playing sound, and moving that sound means stopping
    /// it. Left attached, that stop reads as the song having ended and shuffle skips to the
    /// next one, so shuffle is let go of first and handed the moved copy afterwards.
    /// </summary>
    public void ReroutePlayback(Action reconfigure)
    {
        var move = BeginReroute();
        reconfigure();
        CompleteReroute(move);
    }

    /// <summary>What has to be remembered across a change to the outputs.</summary>
    private sealed record PendingMove(PlaybackHandle? Followed, AudioEngine.RerouteTicket Ticket);

    private PendingMove BeginReroute()
    {
        var followed = _shuffleHandle;
        DetachShuffleHandle();

        return new PendingMove(followed, _services.Engine.BeginReroute());
    }

    private void CompleteReroute(PendingMove move)
    {
        var followed = move.Followed;
        var moved = _services.Engine.CompleteReroute(move.Ticket, id => _services.Library.GetById(id));

        if (followed is not null)
        {
            var replacement = moved.FirstOrDefault(m => ReferenceEquals(m.From, followed))?.To;

            if (replacement is not null)
            {
                _shuffleHandle = replacement;
                replacement.Completed += OnShuffleSoundCompleted;
            }
            else if (moved.Count == 0 && !followed.IsCompleted)
            {
                // Nothing moved, so the sound shuffle was on is still the one playing.
                _shuffleHandle = followed;
                followed.Completed += OnShuffleSoundCompleted;
            }
            else if (_services.Engine.IsHeldForOutput(followed))
            {
                // It has stopped only because there is nothing to play it on, and it is
                // picked up again when there is. Shuffle keeps hold of it without listening
                // for it to end — it already has, and taking that for the end of the track
                // would send shuffle through every sound in the group finding none can play.
                _shuffleHandle = followed;
            }
            else if (ShuffleEnabled)
            {
                AdvanceShuffle();
            }
        }

        SyncPlayingState();

        if (moved.Count > 0)
            StatusMessage = $"Moved {moved.Count} playing sound{(moved.Count == 1 ? "" : "s")} onto the new outputs.";
    }

    [RelayCommand]
    private void ToggleSoundboardMute() => SoundboardMuted = !SoundboardMuted;

    [RelayCommand]
    private void PlayRandom()
    {
        var pool = Results.Where(r => !r.HasProblem).ToList();
        if (pool.Count == 0) return;
        PlayCore(pool[_random.Next(pool.Count)]);
    }

    // -----------------------------------------------------------------------
    // Shuffle
    // -----------------------------------------------------------------------

    /// <summary>
    /// Sounds still to come in the current shuffle, most recent last. A bag rather than a
    /// fresh random pick each time, so everything in the group gets a turn before anything
    /// repeats — which is what people mean by shuffle.
    /// </summary>
    private readonly List<string> _shuffleBag = new();

    private string? _shuffleScope;

    /// <summary>The sound shuffle is currently on, so we know exactly what to wait for.</summary>
    private PlaybackHandle? _shuffleHandle;

    /// <summary>What shuffle has played, oldest first, so Previous has somewhere to go.</summary>
    private readonly List<string> _shuffleHistory = new();

    [ObservableProperty]
    private bool _shuffleEnabled;

    [RelayCommand]
    private void ToggleShuffle() => ShuffleEnabled = !ShuffleEnabled;

    partial void OnShuffleEnabledChanged(bool value)
    {
        DetachShuffleHandle();
        if (!value) return;

        _shuffleBag.Clear();
        _shuffleHistory.Clear();
        _shuffleScope = null;

        // Turning it on should do something immediately, but not cut off a sound that is
        // already running — that one finishes and shuffle takes over from there.
        if (!_services.Engine.IsAnythingPlaying) AdvanceShuffle();
    }

    /// <summary>
    /// Play the next sound in the shuffle. Called when the last one finishes, so it has to
    /// cope with the group having changed, sounds having gone missing, and the group being
    /// emptied out from under it.
    /// </summary>
    /// <summary>Shuffle wanted to play the next sound and had no device to play it on.</summary>
    private bool _shuffleWaitingForOutput;

    private void AdvanceShuffle()
    {
        var pool = Results.Where(r => !r.HasProblem).ToList();
        if (pool.Count == 0)
        {
            ShuffleEnabled = false;
            StatusMessage = "Nothing here to shuffle.";
            return;
        }

        // Changing group or search starts a new shuffle rather than finishing the old one.
        var scope = $"{SelectedNode?.GroupId}|{SelectedNode?.Kind}|{SearchText}|{pool.Count}";
        if (scope != _shuffleScope)
        {
            _shuffleScope = scope;
            _shuffleBag.Clear();
        }

        // With no output open, nothing can start — and finding that out one sound at a time
        // went through the entire group, selected every one of them on the way, and then
        // switched shuffle off. It waits instead, and carries on when a device is back.
        if (!_services.Engine.HasRunningOutput)
        {
            _shuffleWaitingForOutput = true;
            StatusMessage = "No audio device is available — shuffle will carry on when one is.";
            return;
        }

        _shuffleWaitingForOutput = false;

        // Each candidate gets one attempt; a sound that will not start is skipped rather
        // than stalling the whole shuffle.
        for (var attempt = 0; attempt < pool.Count; attempt++)
        {
            if (_shuffleBag.Count == 0) Refill(pool);
            if (_shuffleBag.Count == 0) break;

            var id = _shuffleBag[^1];
            _shuffleBag.RemoveAt(_shuffleBag.Count - 1);

            var next = pool.FirstOrDefault(p => p.Id == id);
            if (next is null) continue;

            SelectedSound = next;

            if (PlayCore(next) is { } handle)
            {
                AdoptShuffleHandle(handle, next.Id);
                Log.Debug($"Shuffle -> '{next.DisplayName}' ({_shuffleBag.Count} left of {pool.Count})");
                return;
            }
        }

        ShuffleEnabled = false;
        StatusMessage = "Shuffle stopped — nothing here could be played.";
    }

    /// <summary>
    /// The sound shuffle was playing has ended. Raised on the audio thread, so hop back to
    /// the interface thread before touching anything.
    /// </summary>
    private void OnShuffleSoundCompleted(object? sender, EventArgs e)
    {
        if (sender is PlaybackHandle handle) handle.Completed -= OnShuffleSoundCompleted;

        Dispatch(() =>
        {
            // Ignore a late completion from a sound shuffle has already moved on from.
            if (!ShuffleEnabled || !ReferenceEquals(sender, _shuffleHandle)) return;

            _shuffleHandle = null;
            AdvanceShuffle();
        });
    }

    /// <summary>
    /// Make <paramref name="handle"/> the sound shuffle is following. Tracking the handle
    /// rather than the sound's id matters: ids let any other sound that happened to be
    /// playing answer for this one, which had shuffle cutting tracks off after seconds.
    /// </summary>
    private void AdoptShuffleHandle(PlaybackHandle handle, string soundId)
    {
        DetachShuffleHandle();

        _shuffleHandle = handle;
        handle.Completed += OnShuffleSoundCompleted;

        _shuffleHistory.Add(soundId);
        if (_shuffleHistory.Count > 200) _shuffleHistory.RemoveAt(0);
    }

    private void DetachShuffleHandle()
    {
        if (_shuffleHandle is not null) _shuffleHandle.Completed -= OnShuffleSoundCompleted;
        _shuffleHandle = null;
    }

    /// <summary>Step back to the sound shuffle played before this one.</summary>
    private bool PlayPreviousShuffled()
    {
        if (_shuffleHistory.Count < 2) return false;

        var previous = FindViewModel(_shuffleHistory[^2]);
        if (previous is null || previous.HasProblem) return false;

        // Drop the current sound and the one we are going back to; playing it adds it again.
        _shuffleHistory.RemoveRange(_shuffleHistory.Count - 2, 2);

        SelectedSound = previous;

        if (PlayCore(previous) is not { } handle) return false;

        AdoptShuffleHandle(handle, previous.Id);
        return true;
    }

    private void Refill(IReadOnlyList<SoundViewModel> pool)
    {
        _shuffleBag.Clear();
        _shuffleBag.AddRange(pool.Select(p => p.Id));

        // Fisher-Yates.
        for (var i = _shuffleBag.Count - 1; i > 0; i--)
        {
            var j = _random.Next(i + 1);
            (_shuffleBag[i], _shuffleBag[j]) = (_shuffleBag[j], _shuffleBag[i]);
        }

        // Avoid following a sound with itself when the bag wraps around.
        if (_shuffleBag.Count > 1 && SelectedSound is not null && _shuffleBag[^1] == SelectedSound.Id)
            (_shuffleBag[^1], _shuffleBag[0]) = (_shuffleBag[0], _shuffleBag[^1]);
    }

    // -----------------------------------------------------------------------
    // Loop
    // -----------------------------------------------------------------------

    /// <summary>
    /// What the loop button acts on: whatever is playing, falling back to the selection so
    /// the button still works before you have pressed anything.
    /// </summary>
    private SoundViewModel? LoopTarget
    {
        get
        {
            // The selection wins. It used to take whichever sound happened to be playing
            // first, which is arbitrary once more than one is going — so the button could
            // set looping on one sound while showing the state of another, and every
            // playback change re-evaluated it and flipped the light back off.
            if (SelectedSound is { } selected) return selected;

            var playing = _services.Engine.Active.FirstOrDefault();
            return playing is not null ? FindViewModel(playing.SoundId) : null;
        }
    }

    [ObservableProperty]
    private bool _loopCurrent;

    [RelayCommand]
    private void ToggleLoopCurrent()
    {
        if (LoopTarget is not { } sound)
        {
            StatusMessage = "Select or play a sound first.";
            return;
        }

        SetLoop(sound, !sound.Entry.Loop);
    }

    /// <summary>Set looping for one sound, on disk and on anything already playing it.</summary>
    public void SetLoop(SoundViewModel sound, bool loop)
    {
        sound.Entry.Loop = loop;
        _services.Library.MarkMetadataDirty();

        foreach (var handle in _services.Engine.Active.Where(h => h.SoundId == sound.Id))
            handle.SetLoop(loop);

        RefreshLoopState();

        // Keep the properties panel's own loop switch in step.
        if (Properties.Sound == sound) Properties.NotifyLoopChanged(loop);
    }

    private void RefreshLoopState() => LoopCurrent = LoopTarget?.Entry.Loop ?? false;

    /// <summary>Called by the properties panel when its own loop switch is used.</summary>
    public void NotifyLoopChanged() => RefreshLoopState();

    /// <summary>
    /// Next. With shuffle on this is the next sound in the shuffle, not the next one down
    /// the list — stepping through in order is exactly what shuffle is meant to avoid.
    /// </summary>
    [RelayCommand]
    private void PlayNext()
    {
        if (ShuffleEnabled) AdvanceShuffle();
        else Step(1);
    }

    /// <summary>Previous. With shuffle on this walks back through what shuffle has played.</summary>
    [RelayCommand]
    private void PlayPrevious()
    {
        if (ShuffleEnabled && PlayPreviousShuffled()) return;
        Step(-1);
    }

    private void Step(int direction)
    {
        if (Results.Count == 0) return;

        var index = SelectedSound is null ? -1 : Results.IndexOf(SelectedSound);
        index = ((index + direction) % Results.Count + Results.Count) % Results.Count;

        SelectedSound = Results[index];
        Play(SelectedSound);
    }

    private void OnPlaybackChanged(object? sender, EventArgs e) => Dispatch(SyncPlayingState);

    private void OnPlaybackFailed(object? sender, string message) =>
        Dispatch(() => StatusMessage = message);

    private void SyncPlayingState()
    {
        var active = _services.Engine.Active;
        PlayingCount = active.Count;

        var playing = active.Select(h => h.SoundId).ToHashSet(StringComparer.Ordinal);

        foreach (var vm in Results)
        {
            var isPlaying = playing.Contains(vm.Id);
            if (vm.IsPlaying != isPlaying) vm.IsPlaying = isPlaying;
            if (!isPlaying && vm.Progress != 0) vm.Progress = 0;
        }

        RefreshLoopState();

        // Shuffle does not advance from here. It waits on the completion of the exact handle
        // it started, which is the only thing that reliably means "that sound has finished".
    }

    // -----------------------------------------------------------------------
    // Live status (meters, progress)
    // -----------------------------------------------------------------------

    [ObservableProperty]
    private double _virtualMicPeak;

    [ObservableProperty]
    private double _virtualMicRms;

    [ObservableProperty]
    private double _monitorPeak;

    [ObservableProperty]
    private double _micInputPeak;

    [ObservableProperty]
    private double _micOutputPeak;

    [ObservableProperty]
    private bool _isTalking;

    [ObservableProperty]
    private string _latencyText = "—";

    [ObservableProperty]
    private string _virtualMicDeviceText = "Not configured";

    /// <summary>Real Windows device name, shown on hover so the alias never hides anything.</summary>
    [ObservableProperty]
    private string? _virtualMicTooltip;

    [ObservableProperty]
    private bool _virtualMicHealthy;

    /// <summary>
    /// Cached so the 20 Hz status refresh does not re-enumerate every audio endpoint.
    /// Refreshed when devices change or the user picks a different output.
    /// </summary>
    private string? _cableOutputName;

    private void RefreshCableBranding()
    {
        var cable = VirtualCable.Detect(_services.Devices,
            _services.Settings.Settings.Audio.VirtualMicDeviceId);

        _cableOutputName = cable?.Output.Name;
    }

    private static readonly TimeSpan LiveEvery = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan LiveEveryWhenHidden = TimeSpan.FromMilliseconds(1000);

    private bool _interfaceShown = true;

    /// <summary>
    /// Whether the window is somewhere it can be seen. Minimised or in the tray, the level
    /// meters and progress bars are being worked out twenty times a second for nobody, and
    /// a soundboard spends most of its life exactly there, behind a game.
    /// </summary>
    public bool InterfaceShown
    {
        get => _interfaceShown;
        set
        {
            if (_interfaceShown == value) return;

            _interfaceShown = value;
            _meterTimer.Interval = value ? LiveEvery : LiveEveryWhenHidden;

            // Straight away on the way back, rather than showing a second-old picture.
            if (value) UpdateLiveState();
        }
    }

    private void UpdateLiveState()
    {
        if (_disposed) return;

        // Saving is not something that only matters when the window is showing.
        _services.Settings.FlushIfDue();
        _services.Library.SaveIfDue();

        if (!_interfaceShown) return;

        var engine = _services.Engine;

        VirtualMicPeak = engine.VirtualMicBus.Meter?.Peak ?? 0;
        VirtualMicRms = engine.VirtualMicBus.Meter?.Rms ?? 0;
        MonitorPeak = engine.MonitorBus.Meter?.Peak ?? 0;

        MicInputPeak = _services.Microphone.InputMeter.Peak;
        MicOutputPeak = _services.Microphone.OutputMeter.Peak;
        IsTalking = _services.Microphone.IsRunning && _services.Microphone.IsTalking;

        VirtualMicHealthy = engine.VirtualMicBus.IsRunning;

        // Show our own label for the cable, but keep the real name one hover away.
        var realName = engine.VirtualMicBus.DeviceName;
        var isCable = realName is not null && realName == _cableOutputName;

        VirtualMicDeviceText = isCable
            ? VirtualCable.OutputAlias
            : realName ?? "Not configured";

        VirtualMicTooltip = isCable ? $"Windows device: {realName}" : realName;
        LatencyText = engine.VirtualMicBus.IsRunning || engine.MonitorBus.IsRunning
            ? $"{engine.EstimatedLatencyMs} ms"
            : "—";

        if (PlayingCount > 0)
        {
            foreach (var handle in engine.Active)
            {
                var vm = _viewModelCache.TryGetValue(handle.SoundId, out var found) ? found : null;
                if (vm is null) continue;
                vm.Progress = handle.Progress;
                vm.IsPaused = handle.IsPaused;
            }
        }

        Properties.UpdateLive();
        Audio.UpdateLive();
        Microphone.UpdateLive();
    }

    // -----------------------------------------------------------------------
    // Sound actions
    // -----------------------------------------------------------------------

    [RelayCommand]
    private void ToggleFavorite(SoundViewModel? sound)
    {
        if (sound is null) return;
        sound.IsFavorite = !sound.IsFavorite;
        _services.Library.NotifyChanged();
    }

    [RelayCommand]
    private void OpenFileLocation(SoundViewModel? sound)
    {
        if (sound is null) return;

        try
        {
            if (File.Exists(sound.FilePath))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{sound.FilePath}\"")
                {
                    UseShellExecute = true
                });
            }
            else if (sound.Directory is not null && Directory.Exists(sound.Directory))
            {
                Process.Start(new ProcessStartInfo(sound.Directory) { UseShellExecute = true });
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Could not open the folder: {ex.Message}";
        }
    }

    [RelayCommand]
    private void RemoveFromLibrary(SoundViewModel? sound)
    {
        if (sound is null) return;

        if (_services.Settings.Settings.General.ConfirmOnDelete)
        {
            var result = MessageBox.Show(
                $"Remove '{sound.DisplayName}' from the library?\n\n" +
                "The file stays on your disk — only the library entry, custom name, image " +
                "and settings are removed.",
                "Remove from library", MessageBoxButton.OKCancel, MessageBoxImage.Question);

            if (result != MessageBoxResult.OK) return;
        }

        _services.Library.RemoveFromLibrary(new[] { sound.Entry });
        _viewModelCache.Remove(sound.Id);
        if (SelectedSound == sound) SelectedSound = null;
    }

    /// <summary>
    /// Same import flow as drag and drop, reached from a file picker. Dragging is faster but
    /// it is not discoverable, and it is awkward with a screen reader.
    /// </summary>
    [RelayCommand]
    private async Task ImportFilesAsync()
    {
        var extensions = string.Join(";", _services.Settings.Settings.Library.Extensions
            .Select(e => "*" + e));

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Choose sound files to import",
            Multiselect = true,
            Filter = $"Audio files|{extensions}|All files|*.*"
        };

        if (dialog.ShowDialog() != true) return;

        var owner = Application.Current.MainWindow;
        if (owner is null) return;

        await Views.ImportFlow.RunAsync(owner, _services, dialog.FileNames, this);
    }

    // -----------------------------------------------------------------------
    // Downloading from YouTube
    // -----------------------------------------------------------------------

    /// <summary>
    /// Where "this library" means, for whatever is being looked at.
    ///
    /// The folder of the sound in hand comes first: with subfolders as groups, that is the
    /// one somebody browsing has in mind, and it is more specific than any watched root.
    /// Failing that, wherever the sounds in this group live, and failing that the main
    /// library.
    /// </summary>
    private string? SuggestedDownloadFolder()
    {
        if (SelectedNode is { Kind: LibraryNodeKind.Group, GroupId: { } groupId })
        {
            // The folder the group is actually tied to, first and above everything else.
            // Having picked a group, that is where its things go — and this is the only
            // answer that works for a group with nothing in it yet, which used to fall all
            // the way through to the main library.
            var backing = _services.Library.FolderForGroup(groupId);
            if (backing is not null) return backing;

            // A group from before groups had folders: fall back to wherever most of its
            // sounds already live.
            var tree = _services.Library.GetGroupTree(groupId);

            var common = _services.Library.Sounds
                .Where(s => s.GroupId is not null && tree.Contains(s.GroupId))
                .Select(s => Folder(s.FilePath))
                .Where(f => f is not null)
                .GroupBy(f => f, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Count())
                .FirstOrDefault()?.Key;

            if (common is not null) return common;
        }

        return Folder(SelectedSound?.Entry.FilePath) ?? MainLibraryFolder();

        static string? Folder(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;

            try { return Path.GetDirectoryName(path); }
            catch { return null; }
        }
    }

    /// <summary>
    /// Fetch a YouTube link as an MP3 into the library being looked at, and put it straight
    /// into the group as well, so it appears where it was asked for rather than needing to
    /// be found and moved afterwards.
    /// </summary>
    /// <summary>
    /// Put each downloaded song's thumbnail on its tile, the same way an image picked by hand
    /// goes on: copied into the artwork cache, so nothing depends on the file beside the song.
    ///
    /// That file is then removed. The picture is inside the song already and in the cache as
    /// well, and a thumbnail next to every download would leave the music folder half pictures.
    /// A song that did not make it into the library keeps its picture, since nothing else has.
    /// </summary>
    private int ApplyDownloadedArtwork(
        IReadOnlyList<SoundEntry> entries, IReadOnlyDictionary<string, string> artwork)
    {
        if (artwork.Count == 0) return 0;

        var byPath = artwork.ToDictionary(
            a => System.IO.Path.GetFullPath(a.Key), a => a.Value, StringComparer.OrdinalIgnoreCase);

        var applied = 0;

        foreach (var entry in entries)
        {
            if (!byPath.TryGetValue(System.IO.Path.GetFullPath(entry.FilePath), out var picture)) continue;
            if (!System.IO.File.Exists(picture)) continue;

            _services.Images.Invalidate(entry.ImagePath);
            if (Core.Library.ImageStore.Store(entry, picture) is null) continue;

            applied++;

            try { System.IO.File.Delete(picture); }
            catch (Exception ex) { Log.Debug($"Could not remove the downloaded thumbnail: {ex.Message}"); }
        }

        if (applied > 0) _services.Library.NotifyChanged();
        return applied;
    }

    [RelayCommand]
    private void DownloadFromYouTube()
    {
        var folder = SuggestedDownloadFolder();
        Log.Info($"Opening the YouTube downloader (into {folder ?? "no folder"}).");

        var dialog = new Views.YouTubeDownloadWindow(_services, folder)
        {
            Owner = Application.Current?.MainWindow
        };

        if (dialog.ShowDialog() != true || dialog.DownloadedPaths.Count == 0) return;

        var files = dialog.DownloadedPaths;
        var groupId = SelectedNode is { Kind: LibraryNodeKind.Group } node ? node.GroupId : null;

        var added = _services.Library.AddFiles(files, groupId);

        // The folder watcher may have got to some of them first, in which case they are
        // already indexed — with whatever group the scan worked out from the folder, which
        // for a group nested inside another is the wrong one. Put them where they were asked
        // for, whichever noticed them.
        var entries = files
            .Select(f => _services.Library.GetByPath(f))
            .Where(e => e is not null)
            .Select(e => e!)
            .ToList();

        if (groupId is not null)
        {
            var misplaced = entries.Where(e => e.GroupId != groupId).ToList();
            if (misplaced.Count > 0) _services.Library.AssignGroup(misplaced, groupId);
        }

        ApplyDownloadedArtwork(entries, dialog.DownloadedArtwork);

        BuildTree();
        RefreshResults();

        if (entries.Count == 0)
        {
            // On disk but not indexed: they landed outside every watched folder.
            StatusMessage = $"Downloaded {files.Count} file(s), but that folder is not in your " +
                            "library so they have not been added. Add it in Settings to see them.";
            return;
        }

        SelectedSound = FindViewModel(entries[0].Id);

        var group = groupId is null ? null : _services.Library.GetGroup(groupId)?.Name;
        var what = entries.Count == 1
            ? $"'{Path.GetFileNameWithoutExtension(files[0])}'"
            : $"{entries.Count} tracks";

        StatusMessage = group is null
            ? $"Downloaded {what}."
            : $"Downloaded {what} into '{group}'.";

        if (dialog.FailedCount > 0)
            StatusMessage += $" {dialog.FailedCount} could not be fetched — see the log.";

        Log.Info($"Added {added.Count} new and {entries.Count - added.Count} already-indexed " +
                 $"file(s) from the downloader.");
    }

    /// <summary>
    /// Show every keybind, with this sound's already found. For when you want the whole
    /// list rather than the one sound.
    /// </summary>
    [RelayCommand]
    private void ShowHotkeysFor(SoundViewModel? sound)
    {
        Hotkeys.Reload();
        Hotkeys.SearchText = sound?.DisplayName ?? string.Empty;
        CurrentPage = NavPage.Hotkeys;
    }

    [RelayCommand]
    private void CreateGroup()
    {
        var parentId = SelectedNode?.Kind == LibraryNodeKind.Group ? SelectedNode.GroupId : null;

        // A folder is made for the group, so the name has to be settled up front rather than
        // renamed afterwards — a folder called "New group" would be no use to anybody.
        var parentFolder = _services.Library.FolderForGroup(parentId) ?? MainLibraryFolder();

        var where = parentFolder is null
            ? "It will not have a folder of its own."
            : $"A folder will be made for it in {parentFolder}.";

        var prompt = new Views.TextPromptWindow(
            parentId is null ? "New group" : "New group inside this one",
            $"Name. {where}",
            "New group")
        {
            Owner = Application.Current?.MainWindow
        };

        if (prompt.ShowDialog() != true || string.IsNullOrWhiteSpace(prompt.Value)) return;

        var group = _services.Library.CreateGroup(prompt.Value.Trim(), parentId, parentFolder);

        BuildTree();
        SelectedNode = FindNode(Nodes, n => n.GroupId == group.Id);

        StatusMessage = group.FolderPath is null
            ? $"Group '{group.Name}' created."
            : $"Group '{group.Name}' created, using {group.FolderPath}.";
    }

    /// <summary>The main library folder, or the first one configured.</summary>
    private string? MainLibraryFolder()
    {
        var folders = _services.Settings.Settings.Library.Folders;

        return folders.FirstOrDefault(f => f.IsMainLibrary && !string.IsNullOrWhiteSpace(f.Path))?.Path
               ?? folders.FirstOrDefault(f => !string.IsNullOrWhiteSpace(f.Path))?.Path;
    }

    [RelayCommand]
    private void DeleteGroup(LibraryNode? node)
    {
        if (node?.Group is null) return;

        var result = MessageBox.Show(
            $"Delete the group '{node.Name}'?\n\n" +
            "Sounds inside it stay in your library and move up to the parent group.",
            "Delete group", MessageBoxButton.OKCancel, MessageBoxImage.Question);

        if (result != MessageBoxResult.OK) return;

        _services.Library.DeleteGroup(node.Group);
        BuildTree();
    }

    /// <summary>Pick a group from a list and move the sound into it.</summary>
    [RelayCommand]
    private void MoveToGroup(SoundViewModel? sound)
    {
        if (sound is null) return;

        var groups = _services.Library.Groups;
        if (groups.Count == 0)
        {
            StatusMessage = "There are no groups yet — make one with the + button in the sidebar.";
            return;
        }

        var dialog = new Views.GroupPickerWindow(groups, sound.Entry.GroupId)
        {
            Owner = Application.Current.MainWindow
        };

        if (dialog.ShowDialog() != true) return;

        AssignToGroup(new[] { sound }, dialog.SelectedGroupId);
    }

    /// <summary>Take a sound back out of its group without removing it from the library.</summary>
    [RelayCommand]
    private void RemoveFromGroup(SoundViewModel? sound)
    {
        if (sound is null) return;

        if (sound.Entry.GroupId is null)
        {
            StatusMessage = $"'{sound.DisplayName}' is not in a group.";
            return;
        }

        AssignToGroup(new[] { sound }, null);
    }

    /// <summary>Move sounds into a group — used by drag and drop in the sidebar.</summary>
    public void AssignToGroup(IEnumerable<SoundViewModel> sounds, string? groupId)
    {
        var entries = sounds.Select(s => s.Entry).ToList();
        if (entries.Count == 0) return;

        _services.Library.AssignGroup(entries, groupId);
        StatusMessage = groupId is null
            ? $"{entries.Count} sound(s) removed from their group."
            : $"{entries.Count} sound(s) moved to '{_services.Library.GetGroup(groupId)?.Name}'.";
    }

    [RelayCommand]
    private void ClearSearch()
    {
        _suppressSearch = true;
        SearchText = string.Empty;
        _suppressSearch = false;
        RefreshResults();
    }

    [RelayCommand]
    private void UseRecentSearch(string? text)
    {
        if (text is null) return;
        SearchText = text;
    }

    [RelayCommand]
    private void CycleViewMode()
    {
        ViewMode = ViewMode switch
        {
            LibraryViewMode.Grid => LibraryViewMode.Compact,
            LibraryViewMode.Compact => LibraryViewMode.List,
            _ => LibraryViewMode.Grid
        };
    }

    [RelayCommand]
    private void TogglePropertiesPanel() => ShowProperties = !ShowProperties;

    // -----------------------------------------------------------------------
    // Global hotkeys
    // -----------------------------------------------------------------------

    public void HandleHotkey(HotkeyBinding binding)
    {
        switch (binding.Action)
        {
            case HotkeyAction.PlaySound when binding.SoundId is not null:
            {
                var vm = FindViewModel(binding.SoundId);
                if (vm is not null) Play(vm);
                break;
            }

            case HotkeyAction.StopAll: _services.Engine.StopAll(); break;
            case HotkeyAction.PauseResume: _services.Engine.TogglePauseAll(); break;
            case HotkeyAction.Next: PlayNext(); break;
            case HotkeyAction.Previous: PlayPrevious(); break;
            case HotkeyAction.Random: PlayRandom(); break;
            case HotkeyAction.MuteSoundboard: ToggleSoundboardMute(); break;
            case HotkeyAction.MuteVirtualMic: ToggleVirtualMicMute(); break;

            case HotkeyAction.MuteMicrophone:
                Microphone.Muted = !Microphone.Muted;
                break;

            case HotkeyAction.TogglePassthrough:
                Microphone.TogglePassthroughCommand.Execute(null);
                break;

            case HotkeyAction.VolumeUp:
                MasterVolume = Math.Clamp(MasterVolume + 0.05f, 0f, 1f);
                break;

            case HotkeyAction.VolumeDown:
                MasterVolume = Math.Clamp(MasterVolume - 0.05f, 0f, 1f);
                break;

            case HotkeyAction.ShowHideWindow:
                ToggleWindowRequested?.Invoke(this, EventArgs.Empty);
                break;
        }
    }

    public event EventHandler? ToggleWindowRequested;

    public void HandlePushToTalk(bool held) => _services.Microphone.PushToTalkHeld = held;

    // -----------------------------------------------------------------------

    private static void Dispatch(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null) return;

        if (dispatcher.CheckAccess()) action();
        else dispatcher.BeginInvoke(action, DispatcherPriority.Background);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _meterTimer.Stop();
        _audioWatch.Stop();
        _services.Supervisor.LookNow -= OnAudioLookNow;
        _searchDebounce.Stop();
        _scanCts?.Cancel();

        _services.Library.LibraryChanged -= OnLibraryChanged;
        _services.Library.ScanProgressChanged -= OnScanProgress;
        _services.Engine.PlaybackChanged -= OnPlaybackChanged;
        _services.Engine.PlaybackFailed -= OnPlaybackFailed;
        _services.Devices.DevicesChanged -= OnDevicesChanged;

        Properties.Dispose();
    }
}
