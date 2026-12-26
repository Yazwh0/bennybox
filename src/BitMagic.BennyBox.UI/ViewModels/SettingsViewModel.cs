using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia;
using Avalonia.Styling;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using BitMagic.BennyBox.Messages;
using BitMagic.BennyBox.Core.Models;
using BitMagic.BennyBox.Core.Services;
using BitMagic.BennyBox.UI.Services;
using Microsoft.Extensions.Logging;

namespace BitMagic.BennyBox.ViewModels;

public partial class SettingsViewModel : ViewModelBase
{
    private readonly IProfileRepository _profileRepository;
    private readonly PlaylistImportService _importService;
    private readonly EpgImportService _epgImportService;
    private readonly SeriesImportService _seriesImportService;
    private readonly MovieImportService _movieImportService;
    private readonly ClipImportService _clipImportService;
    private readonly AccountInfoService _accountInfoService;
    private readonly ISettingsStore _settingsStore;
    private readonly IMetadataEnrichmentService _metadataEnrichmentService;
    private readonly DownloadManager _downloadManager;
    private readonly IUpdateCheckService _updateCheckService;
    private readonly ICredentialProtector _credentialProtector;
    private readonly FavoritesTransfer _favoritesTransfer;
    private readonly ContentPriority _contentPriority;
    private readonly ProfileContentImporter _contentImporter;
    private readonly CategoryFavourites _categoryFavourites;
    private bool _isApplyingSavedPriorityPrefixes;
    private readonly ILogger<SettingsViewModel> _logger;

    private bool _isApplyingSavedTheme;
    private bool _isApplyingSavedWindowOpacity;
    private bool _isApplyingSavedPlaybackTiming;
    private bool _isApplyingSavedTrackPreferences;
    private bool _isApplyingSavedRemoteKeyMode;
    private bool _isApplyingSavedTmdbApiKey;
    private bool _isApplyingSavedCheckForUpdates;
    private bool _isApplyingSavedSimpleMode;

    public string Title => "Settings";

    public ObservableCollection<ProfileSource> Profiles { get; } = [];

    public string[] ThemeOptions { get; } = ["System", "Light", "Dark"];

    // ComboBox source for the Preferred audio/subtitle pickers on SettingsView - "" is the leading
    // entry deliberately (renders as a blank row) so "no preference" is selectable, matching
    // PreferredAudioLanguage/PreferredSubtitleLanguage's blank-means-default/off behavior. Matching
    // against the actual stream is a loose substring match (see PlayerViewModel.FindPreferredTrack),
    // so this list doesn't need to be exhaustive - it's just the common cases up front.
    public string[] CommonLanguages { get; } =
    [
        "", "English", "Spanish", "French", "German", "Italian", "Portuguese", "Dutch", "Russian",
        "Arabic", "Hindi", "Mandarin", "Japanese", "Korean", "Turkish", "Polish", "Swedish"
    ];

    [ObservableProperty]
    private string _selectedTheme = "System";

    // Drives MainWindow's Background via WindowBackgroundOpacityToBrushConverter - 100 is fully
    // opaque (no see-through at all), lower values let more of the OS's AcrylicBlur show through.
    // Default (55) matches the "Smoked Glass" look's original hardcoded SmokedBgTranslucentBrush
    // Opacity before this was made adjustable.
    [ObservableProperty]
    private int _windowBackgroundOpacityPercent = 55;

    // Defaults mirror PlayerViewModel's DefaultSkipInterval/DefaultLoadTimeout/DefaultStallThreshold/
    // DefaultPauseReconnectThreshold - kept in sync manually since there's no shared constants class
    // between the two VMs, only the persisted setting keys they both agree on.

    // How far the skip forward/back transport buttons jump.
    [ObservableProperty]
    private int _skipIntervalSeconds = 30;

    // How long the initial connection attempt gets before "Channel unavailable (timed out)".
    [ObservableProperty]
    private int _loadTimeoutSeconds = 15;

    // How long playback can go with no new frame actually displayed before it's treated as frozen.
    [ObservableProperty]
    private int _stallThresholdSeconds = 5;

    // How long a pause has to last before resuming reconnects from scratch instead of just
    // unpausing, to get ahead of IPTV providers that drop idle connections.
    [ObservableProperty]
    private int _pauseReconnectThresholdSeconds = 45;

    // Loose substring match against whatever the stream/container calls the track (e.g. "English"),
    // applied once per playback - see PlayerViewModel.FindPreferredTrack. Blank means "use whatever
    // the stream defaults to" for audio, and "off" for subtitles specifically.
    [ObservableProperty]
    private string _preferredAudioLanguage = "";

    [ObservableProperty]
    private string _preferredSubtitleLanguage = "";

    // Mirrors RemoteControlServer's RemoteKeyFixedSettingKey - kept as a plain bool here (rather than
    // reading the server's own state) since the server only exists while the remote is actually
    // running, but this setting needs to be readable/settable from Settings regardless.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRemoteKeySessionBound))]
    private bool _isRemoteKeyFixed;

    public bool IsRemoteKeySessionBound
    {
        get => !IsRemoteKeyFixed;
        set => IsRemoteKeyFixed = !value;
    }

    // Read by MainWindowViewModel.CheckForUpdateAsync via the same ISettingsStore key
    // ("CheckForUpdatesAutomatically") - default true (on) so existing installs start checking
    // without needing a migration; only an explicit "false" turns it off.
    [ObservableProperty]
    private bool _checkForUpdatesAutomatically = true;

    // Desktop only (Settings -> Updates): download a new release in the background and install it
    // when the app closes - see MainWindowViewModel and UpdateInstaller. Same "only an explicit
    // false turns it off" rule as CheckForUpdatesAutomatically.
    [ObservableProperty]
    private bool _installUpdatesAutomatically = true;

    // The last update "Check now" found, for MainWindowViewModel to pick up and show in its banner.
    [ObservableProperty]
    private UpdateInfo? _lastFoundUpdate;

    // Deliberately separate from IsBusy/StatusMessage above - those are shared by profile refresh/
    // add/remove and would otherwise disable unrelated buttons (Add Profile, Clear all downloads) or
    // get clobbered by an unrelated status message while a manual update check is in flight.
    [ObservableProperty]
    private bool _isCheckingForUpdates;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUpdateCheckStatus))]
    private string? _updateCheckStatus;

    public bool HasUpdateCheckStatus => !string.IsNullOrEmpty(UpdateCheckStatus);

    // Never changes over the app's lifetime (the assembly's own version), so a plain computed
    // property is enough - no [ObservableProperty]/change notification needed.
    public string CurrentVersion => _updateCheckService.CurrentVersion;

    // See IUpdateCheckService.IsAvailable - false for a Google Play install, whose updates come from Play.
    public bool IsUpdateCheckAvailable => _updateCheckService.IsAvailable;

    // Read by TmdbMetadataEnrichmentService (see BitMagic.BennyBox.Sources.Tmdb) via the same
    // ISettingsStore key ("TmdbApiKey") - fills in Plot/Genre/ReleaseDate/poster for LocalFolder/Sftp
    // movies and shows with no local NFO/poster. Overrides the build's bundled key (see
    // HasEmbeddedTmdbKey) when set; on a build with no bundled key, blank here means enrichment is
    // skipped entirely instead.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowMetadataEnrichmentCard))]
    private string _tmdbApiKey = "";

    // Whether THIS build has a bundled TMDb key at all (see EmbeddedTmdbApiKey) - independent of
    // whatever's typed into TmdbApiKey above. Drives the Settings page's placeholder/description text
    // so it doesn't claim "leave blank to skip" on a build where a blank field still works.
    public bool HasEmbeddedTmdbKey => _metadataEnrichmentService.HasEmbeddedFallback;

    // Whether the "Metadata enrichment" card (with its TmdbApiKey text box) should show at all - only
    // when enrichment genuinely has no key to work with yet, whether embedded or manually entered.
    // Checking HasEmbeddedTmdbKey alone left the card (and its input box) sitting there forever once a
    // key had already been typed in and was working fine - same "nothing to configure once it just
    // works" rationale HasEmbeddedTmdbKey's own card-hiding already applies for the embedded case, just
    // extended to cover a manually-set key too.
    public bool ShowMetadataEnrichmentCard => !HasEmbeddedTmdbKey && string.IsNullOrWhiteSpace(TmdbApiKey);

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatusMessage))]
    private string? _statusMessage;

    public bool HasStatusMessage => !string.IsNullOrEmpty(StatusMessage);

    // Where downloaded movies/episodes/clips land (see DownloadManager) - shown read-only here with a
    // "Change location..." picker, not editable as free text (same rationale as the Movies/TV Shows
    // folder pickers on AddProfileView - a typo'd path is worse than not letting you type one).
    [ObservableProperty]
    private string _downloadsFolderPath = "";

    [ObservableProperty]
    private string _downloadsDiskUsageLabel = "Nothing downloaded yet";

    public SettingsViewModel(
        IProfileRepository profileRepository,
        PlaylistImportService importService,
        EpgImportService epgImportService,
        SeriesImportService seriesImportService,
        MovieImportService movieImportService,
        ClipImportService clipImportService,
        AccountInfoService accountInfoService,
        ISettingsStore settingsStore,
        IMetadataEnrichmentService metadataEnrichmentService,
        DownloadManager downloadManager,
        IUpdateCheckService updateCheckService,
        ICredentialProtector credentialProtector,
        FavoritesTransfer favoritesTransfer,
        ContentPriority contentPriority,
        ProfileContentImporter contentImporter,
        CategoryFavourites categoryFavourites,
        ILogger<SettingsViewModel> logger)
    {
        _contentImporter = contentImporter;
        _categoryFavourites = categoryFavourites;
        _ = categoryFavourites.EnsureLoadedAsync();
        _favoritesTransfer = favoritesTransfer;
        _contentPriority = contentPriority;
        _profileRepository = profileRepository;
        _importService = importService;
        _epgImportService = epgImportService;
        _seriesImportService = seriesImportService;
        _movieImportService = movieImportService;
        _clipImportService = clipImportService;
        _accountInfoService = accountInfoService;
        _settingsStore = settingsStore;
        _metadataEnrichmentService = metadataEnrichmentService;
        _downloadManager = downloadManager;
        _updateCheckService = updateCheckService;
        _credentialProtector = credentialProtector;
        _logger = logger;

        _ = LoadProfilesAsync();
        _ = LoadThemeAsync();
        _ = LoadWindowOpacityAsync();
        _ = LoadPlaybackTimingSettingsAsync();
        _ = LoadTrackPreferencesAsync();
        _ = LoadRemoteKeyModeAsync();
        _ = LoadTmdbApiKeyAsync();
        _ = LoadDownloadsSectionAsync();
        _ = LoadCheckForUpdatesAsync();
        _ = LoadSimpleModeAsync();
        _ = LoadPriorityPrefixesAsync();
    }

    private async Task LoadDownloadsSectionAsync()
    {
        DownloadsFolderPath = await _downloadManager.GetDownloadsRootAsync();
        await RefreshDownloadsDiskUsageAsync();
    }

    private async Task RefreshDownloadsDiskUsageAsync()
    {
        var downloadsProfile = await _downloadManager.GetDownloadsProfileIfExistsAsync();
        if (downloadsProfile is null)
        {
            DownloadsDiskUsageLabel = "Nothing downloaded yet";
            return;
        }

        var totalBytes = await Task.Run(() =>
        {
            long total = 0;
            foreach (var root in new[] { downloadsProfile.LocalMoviesPath, downloadsProfile.LocalSeriesPath, downloadsProfile.LocalClipsPath })
            {
                if (root is null || !Directory.Exists(root))
                {
                    continue;
                }

                foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        total += new FileInfo(file).Length;
                    }
                    catch (IOException)
                    {
                        // Vanished/locked between enumeration and stat - skip it, same rationale as
                        // LocalFileSystem.EnumerateFilesAsync.
                    }
                }
            }
            return total;
        });

        DownloadsDiskUsageLabel = $"{FormatBytes(totalBytes)} used";
    }

    // Called from SettingsView's code-behind after the user picks a new folder (the picker itself
    // needs a TopLevel/StorageProvider, which only the View has - see AddProfileView.axaml.cs for the
    // same split).
    public async Task SetDownloadsLocationAsync(string path)
    {
        await _downloadManager.SetDownloadsRootAsync(path);
        DownloadsFolderPath = path;
        StatusMessage = "New downloads will be saved here from now on - files already downloaded stay where they are.";
    }

    [RelayCommand]
    private async Task ClearAllDownloadsAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            await _downloadManager.ClearAllDownloadsAsync();
            await RefreshDownloadsDiskUsageAsync();
            WeakReferenceMessenger.Default.Send(new ChannelsUpdatedMessage());
            StatusMessage = "Downloads cleared.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Couldn't clear downloads: {ex.Message}";
            _logger.LogError(ex, "Failed to clear all downloads");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task LoadThemeAsync()
    {
        var saved = await _settingsStore.GetAsync("Theme");
        if (saved is null)
        {
            return;
        }

        _isApplyingSavedTheme = true;
        SelectedTheme = saved;
        _isApplyingSavedTheme = false;
    }

    partial void OnSelectedThemeChanged(string value)
    {
        Application.Current!.RequestedThemeVariant = value switch
        {
            "Light" => ThemeVariant.Light,
            "Dark" => ThemeVariant.Dark,
            _ => ThemeVariant.Default
        };

        if (!_isApplyingSavedTheme)
        {
            _ = _settingsStore.SetAsync("Theme", value);
        }
    }

    private async Task LoadWindowOpacityAsync()
    {
        _isApplyingSavedWindowOpacity = true;
        WindowBackgroundOpacityPercent = await GetSavedIntAsync("WindowBackgroundOpacityPercent", WindowBackgroundOpacityPercent);
        _isApplyingSavedWindowOpacity = false;
    }

    partial void OnWindowBackgroundOpacityPercentChanged(int value)
    {
        if (_isApplyingSavedWindowOpacity)
        {
            return;
        }

        _ = _settingsStore.SetAsync("WindowBackgroundOpacityPercent", value.ToString(CultureInfo.InvariantCulture));
    }

    private async Task LoadPlaybackTimingSettingsAsync()
    {
        _isApplyingSavedPlaybackTiming = true;
        SkipIntervalSeconds = await GetSavedIntAsync("PlaybackSkipIntervalSeconds", SkipIntervalSeconds);
        LoadTimeoutSeconds = await GetSavedIntAsync("PlaybackLoadTimeoutSeconds", LoadTimeoutSeconds);
        StallThresholdSeconds = await GetSavedIntAsync("PlaybackStallThresholdSeconds", StallThresholdSeconds);
        PauseReconnectThresholdSeconds = await GetSavedIntAsync("PlaybackPauseReconnectThresholdSeconds", PauseReconnectThresholdSeconds);
        _isApplyingSavedPlaybackTiming = false;
    }

    private async Task<int> GetSavedIntAsync(string key, int fallback)
    {
        var saved = await _settingsStore.GetAsync(key);
        return saved is not null && int.TryParse(saved, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value > 0
            ? value
            : fallback;
    }

    partial void OnSkipIntervalSecondsChanged(int value) => SavePlaybackTimingSetting("PlaybackSkipIntervalSeconds", value);
    partial void OnLoadTimeoutSecondsChanged(int value) => SavePlaybackTimingSetting("PlaybackLoadTimeoutSeconds", value);
    partial void OnStallThresholdSecondsChanged(int value) => SavePlaybackTimingSetting("PlaybackStallThresholdSeconds", value);
    partial void OnPauseReconnectThresholdSecondsChanged(int value) => SavePlaybackTimingSetting("PlaybackPauseReconnectThresholdSeconds", value);

    private void SavePlaybackTimingSetting(string key, int value)
    {
        if (_isApplyingSavedPlaybackTiming || value <= 0)
        {
            return;
        }

        _ = _settingsStore.SetAsync(key, value.ToString(CultureInfo.InvariantCulture));
        WeakReferenceMessenger.Default.Send(new PlaybackTimingSettingsChangedMessage());
    }

    private async Task LoadTrackPreferencesAsync()
    {
        _isApplyingSavedTrackPreferences = true;
        PreferredAudioLanguage = await _settingsStore.GetAsync("PreferredAudioLanguage") ?? "";
        PreferredSubtitleLanguage = await _settingsStore.GetAsync("PreferredSubtitleLanguage") ?? "";
        _isApplyingSavedTrackPreferences = false;
    }

    partial void OnPreferredAudioLanguageChanged(string value) => SaveTrackPreference("PreferredAudioLanguage", value);
    partial void OnPreferredSubtitleLanguageChanged(string value) => SaveTrackPreference("PreferredSubtitleLanguage", value);

    private void SaveTrackPreference(string key, string value)
    {
        if (_isApplyingSavedTrackPreferences)
        {
            return;
        }

        _ = _settingsStore.SetAsync(key, value);
        WeakReferenceMessenger.Default.Send(new PlaybackTrackPreferencesChangedMessage());
    }

    private async Task LoadRemoteKeyModeAsync()
    {
        _isApplyingSavedRemoteKeyMode = true;
        IsRemoteKeyFixed = await _settingsStore.GetAsync("RemoteKeyFixed") == "true";
        _isApplyingSavedRemoteKeyMode = false;
    }

    // No message to send here, unlike playback timing/track preferences - RemoteControlServer reads
    // this setting fresh every time it starts or regenerates a code rather than caching it, so
    // there's no running instance's state to keep in sync.
    partial void OnIsRemoteKeyFixedChanged(bool value)
    {
        if (_isApplyingSavedRemoteKeyMode)
        {
            return;
        }

        _ = _settingsStore.SetAsync("RemoteKeyFixed", value ? "true" : "false");
    }

    // "Simple picture mode" (Android): a pictures-first home screen with no menus, for people who
    // find reading or typing hard (e.g. aphasia). See SimpleHomeView. Off unless explicitly turned on.
    [ObservableProperty]
    private bool _isSimpleMode;

    // "Show first": comma-separated name prefixes (e.g. "UK, US") whose categories and channels sort to
    // the top of TV, Guide, Films, Shows and Videos - see PriorityOrder/ContentPriority. Bound with
    // UpdateSourceTrigger=LostFocus, so the pages reload once when editing finishes, not per keystroke.
    [ObservableProperty]
    private string _priorityPrefixes = string.Empty;

    private async Task LoadPriorityPrefixesAsync()
    {
        _isApplyingSavedPriorityPrefixes = true;
        PriorityPrefixes = await _settingsStore.GetAsync(PriorityOrder.SettingKey) ?? string.Empty;
        _isApplyingSavedPriorityPrefixes = false;
    }

    partial void OnPriorityPrefixesChanged(string value)
    {
        if (_isApplyingSavedPriorityPrefixes)
        {
            return;
        }

        var normalised = string.Join(", ", PriorityOrder.Parse(value));
        _ = SavePriorityPrefixesAsync(normalised);
    }

    private async Task SavePriorityPrefixesAsync(string value)
    {
        await _settingsStore.SetAsync(PriorityOrder.SettingKey, value);
        _contentPriority.Set(value);
        WeakReferenceMessenger.Default.Send(new ChannelsUpdatedMessage());
    }

    private async Task LoadSimpleModeAsync()
    {
        _isApplyingSavedSimpleMode = true;
        IsSimpleMode = await _settingsStore.GetAsync("SimpleMode") == "true";
        _isApplyingSavedSimpleMode = false;
    }

    partial void OnIsSimpleModeChanged(bool value)
    {
        if (_isApplyingSavedSimpleMode)
        {
            return;
        }

        _ = _settingsStore.SetAsync("SimpleMode", value ? "true" : "false");
    }

    private async Task LoadCheckForUpdatesAsync()
    {
        _isApplyingSavedCheckForUpdates = true;
        CheckForUpdatesAutomatically = await _settingsStore.GetAsync("CheckForUpdatesAutomatically") != "false";
        InstallUpdatesAutomatically = await _settingsStore.GetAsync("InstallUpdatesAutomatically") != "false";
        _isApplyingSavedCheckForUpdates = false;
    }

    partial void OnInstallUpdatesAutomaticallyChanged(bool value)
    {
        if (_isApplyingSavedCheckForUpdates)
        {
            return;
        }

        _ = _settingsStore.SetAsync("InstallUpdatesAutomatically", value ? "true" : "false");
    }

    partial void OnCheckForUpdatesAutomaticallyChanged(bool value)
    {
        if (_isApplyingSavedCheckForUpdates)
        {
            return;
        }

        _ = _settingsStore.SetAsync("CheckForUpdatesAutomatically", value ? "true" : "false");
    }

    [RelayCommand]
    private async Task CheckForUpdatesNowAsync()
    {
        IsCheckingForUpdates = true;
        UpdateCheckStatus = null;
        try
        {
            var update = await _updateCheckService.CheckForUpdateAsync();
            UpdateCheckStatus = update is not null ? $"Version {update.Version} is available." : "You're up to date.";
            if (update is not null)
            {
                // Cleared first so finding the same version again still notifies (records compare
                // by value), e.g. to bring back a banner that was dismissed.
                LastFoundUpdate = null;
                LastFoundUpdate = update;
            }
        }
        finally
        {
            IsCheckingForUpdates = false;
        }
    }

    private async Task LoadTmdbApiKeyAsync()
    {
        _isApplyingSavedTmdbApiKey = true;
        TmdbApiKey = await _settingsStore.GetAsync("TmdbApiKey") ?? "";
        _isApplyingSavedTmdbApiKey = false;
    }

    partial void OnTmdbApiKeyChanged(string value)
    {
        if (_isApplyingSavedTmdbApiKey)
        {
            return;
        }

        _ = _settingsStore.SetAsync("TmdbApiKey", value.Trim());
    }

    private async Task LoadProfilesAsync()
    {
        // The Downloads profile is a real LocalFolder ProfileSource (see DownloadManager) but isn't
        // meant to be managed like a user-added one - no Edit/Refresh/Delete buttons for it here, it
        // gets its own section instead (folder location, disk usage, clear all).
        var downloadsProfile = await _downloadManager.GetDownloadsProfileIfExistsAsync();
        var profiles = await _profileRepository.GetAllAsync();
        Profiles.Clear();
        foreach (var profile in profiles)
        {
            if (downloadsProfile is not null && profile.Id == downloadsProfile.Id)
            {
                continue;
            }

            Profiles.Add(profile);
        }

        OnPropertyChanged(nameof(HasShareableProfiles));
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB"];
        double value = bytes;
        var unitIndex = 0;
        while (value >= 1024 && unitIndex < units.Length - 1)
        {
            value /= 1024;
            unitIndex++;
        }
        return $"{value:0.#} {units[unitIndex]}";
    }

    // Desktop's "QR code for phone" buttons - see ProfileSetupCode. A manually entered TMDb key rides
    // along too (an embedded one is already in every release build, so there's nothing to carry).
    public bool HasShareableProfiles => Profiles.Any(ProfileSetupCode.CanShare);

    public string BuildSetupCode(ProfileSource? onlyProfile = null)
    {
        var profiles = onlyProfile is not null ? [onlyProfile] : Profiles.Where(p => p.IsEnabled).ToList();
        // "Set up phone..." also carries the favourite categories starred here (and nothing else of
        // the settings, so the phone's own theme and so on are left alone) - picking them on the big
        // screen for a simple-mode phone is the point of having the star on desktop.
        var settings = onlyProfile is null && _categoryFavourites.Items.Count > 0
            ? new SharedSettings { FavouriteCategories = _categoryFavourites.Serialise() }
            : null;
        return ProfileSetupCode.Encode(profiles, _credentialProtector, HasEmbeddedTmdbKey ? null : TmdbApiKey, settings);
    }

    // Android's "Scan QR code" (and its paste fallback). Profiles this device already has (same server
    // and username) are skipped, so scanning the same code twice doesn't create duplicates.
    [RelayCommand]
    private async Task ImportSetupCodeAsync(string? code)
    {
        if (IsBusy)
        {
            return;
        }

        if (!ProfileSetupCode.TryDecode(code, _credentialProtector, out var setup, out var error))
        {
            StatusMessage = error;
            return;
        }

        if (setup.TmdbApiKey is { } tmdbKey && !HasEmbeddedTmdbKey && string.IsNullOrWhiteSpace(TmdbApiKey))
        {
            TmdbApiKey = tmdbKey;
        }

        var results = new List<string>();
        foreach (var profile in setup.Profiles)
        {
            if (Profiles.Any(existing => ProfileSetupCode.IsSameAccount(existing, profile)))
            {
                results.Add($"'{profile.Name}' is already set up.");
                continue;
            }

            await AddProfileAsync(profile);
            if (StatusMessage is { } message)
            {
                results.Add(message);
            }
        }

        // Favourites after profiles: they can only match content that's been imported, which for a
        // code that also carries sources means the AddProfileAsync imports just above.
        if (setup.Favorites.Count > 0)
        {
            try
            {
                var (added, notFound) = await _favoritesTransfer.ImportAsync(setup.Favorites);
                results.Add(notFound > 0
                    ? $"Added {added} favourites ({notFound} not found on this device)."
                    : $"Added {added} favourites.");
                WeakReferenceMessenger.Default.Send(new FavoritesUpdatedMessage());
            }
            catch (Exception ex)
            {
                results.Add($"Couldn't add favourites: {ex.Message}");
                _logger.LogError(ex, "Failed to import favourites from a setup code");
            }
        }

        // Settings last, so a code that turns on simple picture mode only switches into it once the
        // favourites it shows are already in place.
        if (setup.Settings is { } settings)
        {
            ApplySharedSettings(settings);
            results.Add("Applied settings.");
        }

        StatusMessage = results.Count > 0 ? string.Join(Environment.NewLine, results) : "Setup code applied.";
    }

    // Android's "Share setup" QR: any mix of this device's settings, favourites and sources (sources
    // carry passwords, so the UI leaves them off by default).
    // Finding favourites means reading every channel/film list, which can take a while on a big
    // account - so the dialog fetches them once (ExportFavoritesAsync) and rebuilds the code from that
    // as its switches change.
    public Task<IReadOnlyList<SharedFavorite>> ExportFavoritesAsync() => _favoritesTransfer.ExportAsync();

    public string BuildShareCode(bool includeSettings, IReadOnlyList<SharedFavorite>? favorites, bool includeSources)
    {
        var profiles = includeSources ? Profiles.Where(p => p.IsEnabled).ToList() : [];
        return ProfileSetupCode.Encode(profiles, _credentialProtector,
            includeSources && !HasEmbeddedTmdbKey ? TmdbApiKey : null,
            includeSettings ? CaptureSharedSettings() : null,
            favorites);
    }

    private SharedSettings CaptureSharedSettings() => new()
    {
        Theme = SelectedTheme,
        SkipIntervalSeconds = SkipIntervalSeconds,
        LoadTimeoutSeconds = LoadTimeoutSeconds,
        StallThresholdSeconds = StallThresholdSeconds,
        PauseReconnectThresholdSeconds = PauseReconnectThresholdSeconds,
        PreferredAudioLanguage = PreferredAudioLanguage,
        PreferredSubtitleLanguage = PreferredSubtitleLanguage,
        CheckForUpdatesAutomatically = CheckForUpdatesAutomatically,
        SimpleMode = IsSimpleMode,
        PriorityPrefixes = PriorityPrefixes,
        FavouriteCategories = _categoryFavourites.Items.Count > 0 ? _categoryFavourites.Serialise() : null,
    };

    // Each property's own OnChanged handler saves it, exactly as if it had been changed by hand.
    private void ApplySharedSettings(SharedSettings s)
    {
        if (s.Theme is { } theme && ThemeOptions.Contains(theme))
        {
            SelectedTheme = theme;
        }

        if (s.SkipIntervalSeconds is { } skip) SkipIntervalSeconds = skip;
        if (s.LoadTimeoutSeconds is { } timeout) LoadTimeoutSeconds = timeout;
        if (s.StallThresholdSeconds is { } stall) StallThresholdSeconds = stall;
        if (s.PauseReconnectThresholdSeconds is { } reconnect) PauseReconnectThresholdSeconds = reconnect;
        if (s.PreferredAudioLanguage is { } audio) PreferredAudioLanguage = audio;
        if (s.PreferredSubtitleLanguage is { } subtitles) PreferredSubtitleLanguage = subtitles;
        if (s.CheckForUpdatesAutomatically is { } checkUpdates) CheckForUpdatesAutomatically = checkUpdates;
        if (s.PriorityPrefixes is { } prefixes) PriorityPrefixes = prefixes;
        if (s.FavouriteCategories is { } categories) _categoryFavourites.Replace(categories);
        if (s.SimpleMode is { } simple) IsSimpleMode = simple;
    }

    public async Task AddProfileAsync(ProfileSource profile)
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        StatusMessage = $"Importing '{profile.Name}'...";
        try
        {
            profile.SortOrder = Profiles.Count;
            await _profileRepository.AddAsync(profile);
            StatusMessage = $"Added '{profile.Name}': {await ImportProfileContentAsync(profile)}.";
        }
        catch (Exception ex)
        {
            // The profile itself may already be in the database (AddAsync ran before whatever threw) -
            // still reload the list below so it shows up and can be edited/retried, even though import
            // failed. Without this, a save-then-throw here used to leave the profile in the DB but
            // invisible in the UI, with no way to reach it again.
            StatusMessage = $"Failed to add '{profile.Name}': {ex.Message}";
            _logger.LogError(ex, "Failed to add profile {ProfileName}", profile.Name);
        }
        finally
        {
            await LoadProfilesAsync();
            WeakReferenceMessenger.Default.Send(new ChannelsUpdatedMessage());
            IsBusy = false;
        }
    }

    // Edited connection details are saved unconditionally first so they're never lost even if the
    // account-info ping below fails (e.g. the new server is briefly unreachable) - the user can
    // still hit Refresh later once it's back.
    public async Task EditProfileAsync(ProfileSource profile)
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        StatusMessage = $"Updating '{profile.Name}'...";
        try
        {
            await _profileRepository.UpdateAsync(profile);
            await RefreshAccountInfoAsync(profile);
            StatusMessage = $"Updated '{profile.Name}'. Refresh to re-import with the new settings.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Update failed: {ex.Message}";
            _logger.LogError(ex, "Failed to update profile {ProfileName}", profile.Name);
        }
        finally
        {
            await LoadProfilesAsync();
            WeakReferenceMessenger.Default.Send(new ChannelsUpdatedMessage());
            IsBusy = false;
        }
    }

    // Runs every import step (channels/EPG, series, movies, account info) independently so a failure
    // in one - e.g. an SFTP permission error while listing a movies path - doesn't stop the others from
    // running or prevent the caller's profile-list reload. Used by both AddProfileAsync (first import)
    // and RefreshProfileAsync (re-import).
    private async Task<string> ImportProfileContentAsync(ProfileSource profile)
    {
        var messages = new List<string>();

        // The same import a background refresh does (see AutoRefresh), then the account details.
        messages.Add(await _contentImporter.ImportAllAsync(profile));

        try
        {
            await RefreshAccountInfoAsync(profile);
        }
        catch (Exception ex)
        {
            messages.Add($"account info failed: {ex.Message}");
            _logger.LogError(ex, "Failed to refresh account info for profile {ProfileName}", profile.Name);
        }

        return string.Join(", ", messages);
    }

    // No-op for profile types with no account info to report (e.g. M3U) - see AccountInfoService.
    private async Task RefreshAccountInfoAsync(ProfileSource profile)
    {
        var accountInfo = await _accountInfoService.GetAccountInfoAsync(profile);
        if (accountInfo is null)
        {
            return;
        }

        profile.XtreamStatus = accountInfo.Status;
        profile.XtreamExpiryUtc = accountInfo.ExpiryUtc;
        profile.XtreamMaxConnections = accountInfo.MaxConnections;
        await _profileRepository.UpdateAsync(profile);
    }

    [RelayCommand]
    private async Task RefreshProfileAsync(ProfileSource? profile)
    {
        if (profile is null || IsBusy)
        {
            return;
        }

        IsBusy = true;
        StatusMessage = $"Refreshing '{profile.Name}'...";
        try
        {
            StatusMessage = $"Refreshed '{profile.Name}': {await ImportProfileContentAsync(profile)}.";
        }
        finally
        {
            await LoadProfilesAsync();
            WeakReferenceMessenger.Default.Send(new ChannelsUpdatedMessage());
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task DeleteProfileAsync(ProfileSource? profile)
    {
        if (profile is null || IsBusy)
        {
            return;
        }

        await _profileRepository.DeleteAsync(profile.Id);
        await LoadProfilesAsync();
        WeakReferenceMessenger.Default.Send(new ChannelsUpdatedMessage());
    }

    // Hides (or brings back) everything a profile contributes without touching its settings or
    // imported content - see ProfileSource.IsEnabled. ChannelsUpdatedMessage makes every page reload
    // from the now-filtered profile list.
    [RelayCommand]
    private async Task ToggleProfileEnabledAsync(ProfileSource? profile)
    {
        if (profile is null || IsBusy)
        {
            return;
        }

        profile.IsEnabled = !profile.IsEnabled;
        await _profileRepository.UpdateAsync(profile);
        StatusMessage = profile.IsEnabled ? $"Enabled '{profile.Name}'." : $"Disabled '{profile.Name}'.";
        await LoadProfilesAsync();
        WeakReferenceMessenger.Default.Send(new ChannelsUpdatedMessage());
    }
}
