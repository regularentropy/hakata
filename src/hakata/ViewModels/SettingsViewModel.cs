using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Net.Http;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;

namespace Hakata.ViewModels;

/// <summary>
/// The settings dialog: the speech and display fields and the save / cancel actions. The provider list
/// lives in <see cref="ProvidersViewModel"/>, the model routing and efforts in <see cref="SlotsViewModel"/>.
/// </summary>
public sealed partial class SettingsViewModel : Observable, IDisposable
{
    readonly SettingsService settingsService;
    internal SettingsService Service => settingsService;

    [ObservableProperty] private string? speechUrl;
    [ObservableProperty] private string? soundVoice;
    [ObservableProperty] private string? soundUrl;
    [ObservableProperty] private decimal speechPricePerMinute;
    [ObservableProperty] private decimal soundPricePerMChars;
    [ObservableProperty] private bool cacheSound;
    [ObservableProperty] private decimal soundCacheEntries;
    [ObservableProperty] private bool transliteration;
    [ObservableProperty] private decimal transliterationMaxChars;
    [ObservableProperty] private decimal sidebarWidth;
    [ObservableProperty] private ThemeChoice selectedTheme;
    [ObservableProperty] private bool transliterationOnSource;
    [ObservableProperty] private bool saveExtras;
    [ObservableProperty] private decimal alternativesCount;
    [ObservableProperty] private decimal temperature;
    [ObservableProperty] private bool limitMaxTokens;
    [ObservableProperty] private decimal maxTokens;
    [ObservableProperty] private string? proxyUrl;
    [ObservableProperty] private bool modelsAdvancedExpanded;
    [ObservableProperty] private bool networkAdvancedExpanded;
    [ObservableProperty] private int settingsTab;
    [ObservableProperty] private string error = "";
    [ObservableProperty] private bool isError = true;
    [ObservableProperty] private bool isDirty;

    /// <summary>The Save button says there is something to lose: any persisted field was edited
    /// since the dialog opened or the last successful Save.</summary>
    public string SaveText => IsDirty ? "Save (unsaved changes)  Enter" : "Save  Enter";

    partial void OnIsDirtyChanged(bool value) => OnPropertyChanged(nameof(SaveText));

    /// <summary>True while the dialog's fields are being loaded or rebuilt from a catalog answer,
    /// so those writes never mark the dialog dirty.</summary>
    bool loading;
    string? lastSoundModel;
    string? lastSoundProvider;

    public sealed record ThemeChoice(ThemeMode Value, string Label);

    public static IReadOnlyList<ThemeChoice> ThemeChoices { get; } =
    [
        new(ThemeMode.System, "Follow OS"),
        new(ThemeMode.Light, "Light"),
        new(ThemeMode.Dark, "Dark"),
    ];

    public bool IsExactFidelity => Temperature == 0.0m;
    public bool IsBalancedFidelity => Temperature == 0.2m;
    public bool IsNaturalFidelity => Temperature == 0.6m;
    public bool IsCreativeFidelity => Temperature == 1.0m;

    public bool ShowHighCreativityWarning => Temperature > 1.0m;

    public bool ShowEffortOverridesFidelity =>
        !string.IsNullOrWhiteSpace(Slots.ReasoningEffort) ||
        !string.IsNullOrWhiteSpace(Slots.BasicEffort) ||
        !string.IsNullOrWhiteSpace(Slots.StandardEffort) ||
        !string.IsNullOrWhiteSpace(Slots.BestEffort);

    partial void OnTemperatureChanged(decimal value)
    {
        OnPropertyChanged(nameof(IsExactFidelity));
        OnPropertyChanged(nameof(IsBalancedFidelity));
        OnPropertyChanged(nameof(IsNaturalFidelity));
        OnPropertyChanged(nameof(IsCreativeFidelity));
        OnPropertyChanged(nameof(ShowHighCreativityWarning));
    }

    [RelayCommand] void SelectExactFidelity() => Temperature = 0.0m;
    [RelayCommand] void SelectBalancedFidelity() => Temperature = 0.2m;
    [RelayCommand] void SelectNaturalFidelity() => Temperature = 0.6m;
    [RelayCommand] void SelectCreativeFidelity() => Temperature = 1.0m;

    partial void OnLimitMaxTokensChanged(bool value)
    {
        if (!loading && value && MaxTokens <= 0)
            MaxTokens = 4096;
    }

    // the persisted fields of this VM; Error/IsError/IsDirty/SettingsTab and the URL hints are not edits
    static readonly HashSet<string> EditableProperties = new(StringComparer.Ordinal)
    {
        nameof(SpeechUrl), nameof(SoundVoice), nameof(SoundUrl), nameof(SpeechPricePerMinute),
        nameof(SoundPricePerMChars), nameof(CacheSound), nameof(SoundCacheEntries), nameof(Transliteration),
        nameof(TransliterationMaxChars), nameof(SidebarWidth), nameof(SelectedTheme), nameof(TransliterationOnSource),
        nameof(SaveExtras), nameof(AlternativesCount), nameof(Temperature), nameof(LimitMaxTokens), nameof(MaxTokens), nameof(ProxyUrl),
    };

    // the persisted slot pickers on the Models tab (EffortHint and friends are computed, not edits)
    static readonly HashSet<string> EditableSlotProperties = new(StringComparer.Ordinal)
    {
        nameof(SlotsViewModel.BasicModel), nameof(SlotsViewModel.StandardModel), nameof(SlotsViewModel.BestModel),
        nameof(SlotsViewModel.BasicProvider), nameof(SlotsViewModel.StandardProvider), nameof(SlotsViewModel.BestProvider),
        nameof(SlotsViewModel.SpeechProvider), nameof(SlotsViewModel.SoundProvider),
        nameof(SlotsViewModel.SpeechModel), nameof(SlotsViewModel.SoundModel),
        nameof(SlotsViewModel.ReasoningEffort), nameof(SlotsViewModel.BasicEffort),
        nameof(SlotsViewModel.StandardEffort), nameof(SlotsViewModel.BestEffort),
    };

    /// <summary>Any edit to a persisted field marks the dialog dirty until a successful Save.</summary>
    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (!loading && e.PropertyName is { } name && EditableProperties.Contains(name))
            IsDirty = true;
    }

    /// <summary>Provider-row edits arrive through these callbacks; catalog answers do not.</summary>
    void MarkDirty()
    {
        if (!loading) IsDirty = true;
    }

    /// <summary>One footer status line: red only when <paramref name="error"/> (the default — a
    /// refusal or a failed action), muted hint color for confirmations like a saved export.</summary>
    public void Say(string message, bool error = true)
    {
        Error = message;
        IsError = error;
    }

    /// <summary>The providers tab: the rows, their listings and the reload that fills the pickers.</summary>
    public ProvidersViewModel Providers { get; }

    /// <summary>The models tab: the per-slot routing and the reasoning efforts.</summary>
    public SlotsViewModel Slots { get; }

    /// <summary>The profiles tab: the named data directories and the switch / create actions.</summary>
    public ProfilesViewModel Profiles { get; }

    /// <summary>The presets tab: rename, reorder, import and export of the named option bundles.</summary>
    public PresetsViewModel Presets { get; }

    /// <summary>The glossary tab: structured terminology rules per profile and language pair.</summary>
    public GlossaryViewModel Glossary { get; }

    /// <summary>The about tab: the build, its links and the update check.</summary>
    public AboutViewModel About { get; }

    /// <summary>Voices the selected speech model publishes, else the OpenAI-compatible names.</summary>
    public BatchObservableCollection<string> SoundVoices { get; } = [];

    /// <summary>One custom HTTP header row in the Network &amp; headers section.</summary>
    public sealed partial class CustomHeaderRow : Observable
    {
        readonly SettingsViewModel owner;

        internal CustomHeaderRow(SettingsViewModel owner, string? name, string? value)
        {
            this.owner = owner;
            this.name = name;
            this.value = value;
        }

        [ObservableProperty] private string? name;
        [ObservableProperty] private string? value;

        partial void OnNameChanged(string? value) => owner.MarkDirty();
        partial void OnValueChanged(string? value) => owner.MarkDirty();

        [RelayCommand]
        void Remove() => owner.RemoveCustomHeader(this);
    }

    public ObservableCollection<CustomHeaderRow> CustomHeaders { get; } = [];

    /// <summary>Stand-in for a provider that publishes no voice list: the OpenAI names.</summary>
    static readonly string[] FallbackVoices = ["alloy", "ash", "ballad", "coral", "echo", "fable", "nova", "onyx", "sage", "shimmer", "verse"];

    /// <summary>No provider on file: the dialog presents itself as first-run setup.</summary>
    public bool IsFirstRun { get; }

    public string WindowTitle => IsFirstRun ? "Set up your provider" : "Settings";
    public string CancelText => IsFirstRun ? "Later  Esc" : "Cancel  Esc";

    /// <summary>The dialog owns no window reference: it asks whoever wired it up to close.</summary>
    public event EventHandler? CloseRequested;

    /// <summary>Raised when a save applied the new settings live but could not persist them: the header
    /// model label is stale until republished the way RefreshProviderLabel does after a successful write.</summary>
    public event Action? LabelRefreshRequested;

    public SettingsViewModel(SettingsService settingsService) : this(settingsService, new HttpClient { Timeout = TimeSpan.FromSeconds(30) }) { }

    public SettingsViewModel(SettingsService settingsService, HttpClient http)
    {
        loading = true;
        this.settingsService = settingsService;
        var settings = settingsService.Settings;
        speechUrl = settings.SpeechUrl;
        soundVoice = settings.SoundVoice;
        soundUrl = settings.SoundUrl;
        speechPricePerMinute = (decimal)settings.SpeechPricePerMinute;
        soundPricePerMChars = (decimal)settings.SoundPricePerMChars;
        cacheSound = settings.CacheSound;
        soundCacheEntries = settings.SoundCacheEntries;
        transliteration = settings.Transliteration;
        transliterationMaxChars = settings.TransliterationMaxChars;
        transliterationOnSource = settings.TransliterationOnSource;
        saveExtras = settings.SaveExtras;
        alternativesCount = settings.Options.AlternativesCount;
        temperature = Math.Round((decimal)Math.Clamp(settings.Temperature, 0.0, 2.0), 2);
        limitMaxTokens = settings.MaxTokens > 0;
        maxTokens = Math.Max(0, settings.MaxTokens);
        proxyUrl = settings.ProxyUrl;
        foreach (var header in settings.CustomHeaders ?? [])
            CustomHeaders.Add(new CustomHeaderRow(this, header.Name, header.Value));
        CustomHeaders.CollectionChanged += (_, _) => MarkDirty();
        modelsAdvancedExpanded = limitMaxTokens || (temperature is not (0.0m or 0.2m or 0.6m or 1.0m));
        networkAdvancedExpanded = !string.IsNullOrWhiteSpace(proxyUrl) || CustomHeaders.Count > 0;
        sidebarWidth = (decimal)settings.SidebarWidth;
        selectedTheme = ThemeChoices.FirstOrDefault(t => t.Value == settings.Theme) ?? ThemeChoices[0];
        Providers = new ProvidersViewModel(this, http, settings);
        Slots = new SlotsViewModel(this, settings);
        Profiles = new ProfilesViewModel(refresh: false);
        Presets = new PresetsViewModel(settingsService, null, m => Say(m), manageOnly: true);
        Glossary = new GlossaryViewModel(settingsService, m => Say(m));
        var metadata = new AppMetadata();
        About = new AboutViewModel(metadata, new UpdateService(metadata, http), settings);
        IsFirstRun = !settings.HasProvider;
        // first run is provider setup and the About tab is hidden then, so it always opens on Providers
        settingsTab = IsFirstRun ? 0 : Math.Clamp(settings.SettingsTab, 0, AppSettings.SettingsTabCount - 1);
        // slot picker and update-toggle edits mark the dialog dirty; profiles and presets act and
        // persist immediately, so they never do
        Slots.PropertyChanged += (_, e) =>
        {
            if (!loading && e.PropertyName is { } n && EditableSlotProperties.Contains(n)) IsDirty = true;
            if (e.PropertyName is nameof(SlotsViewModel.ReasoningEffort) or nameof(SlotsViewModel.BasicEffort)
                or nameof(SlotsViewModel.StandardEffort) or nameof(SlotsViewModel.BestEffort))
                OnPropertyChanged(nameof(ShowEffortOverridesFidelity));
        };
        About.PropertyChanged += (_, e) =>
        {
            if (!loading && e.PropertyName == nameof(AboutViewModel.AutoCheck)) IsDirty = true;
        };
        RefreshSoundVoices(); // seeds the voice picker before the catalog answers
        if (Providers.HasLoadedAnyCatalog)
        {
            Slots.OnCatalogsLoaded(reportStatus: false);
            RefreshSoundVoices();
        }
        // no catalog fetch on open (#0081): it lagged the dialog, and the Refresh button or a
        // connection-field edit loads the pickers on demand
        loading = false;
    }

    // ---- callbacks from the providers tab ---------------------------------

    /// <summary>A row was added or removed: the pickers and effort lists read the list.</summary>
    internal void OnProvidersChanged() { MarkDirty(); Slots.OnProvidersChanged(); }

    /// <summary>A row's extra-models line changed: the pickers widen, the slot labels follow.</summary>
    internal void OnExtraModelsChanged() { MarkDirty(); Slots.OnExtraModelsChanged(); }

    /// <summary>A row was renamed: the slots store names, so the rename carries them.</summary>
    internal void OnProviderRenamed(string? oldName, string? newName) { MarkDirty(); Slots.OnProviderRenamed(oldName, newName); }

    /// <summary>The speech provider changed: the speech URL hint names the new endpoint.</summary>
    internal void OnSpeechProviderChanged() { MarkDirty(); OnPropertyChanged(nameof(SpeechUrlHint)); }

    /// <summary>The sound provider changed: the sound URL hint names the new endpoint.</summary>
    internal void OnSoundProviderChanged() { MarkDirty(); OnPropertyChanged(nameof(SoundUrlHint)); }

    /// <summary>A connection field changed: the speech URL hints name the provider's endpoint.</summary>
    internal void OnConnectionChanged()
    {
        MarkDirty();
        OnPropertyChanged(nameof(SpeechUrlHint));
        OnPropertyChanged(nameof(SoundUrlHint));
    }

    /// <summary>A row's default model changed: the efforts and prices read the model a slot sends to.</summary>
    internal void OnDefaultModelChanged() { MarkDirty(); Slots.OnDefaultModelChanged(); }

    /// <summary>The listings answered: rebuild the slots, then the voice picker, and clear the error.</summary>
    internal void OnCatalogsLoaded()
    {
        loading = true; // a catalog answer rebuilds pickers, it is not a user edit
        try
        {
            Slots.OnCatalogsLoaded();
            RefreshSoundVoices();
        }
        finally { loading = false; }
        Say("");
    }

    // ---- voices -----------------------------------------------------------

    /// <summary>
    /// Offers the voices the sound provider publishes for the selected speech model, fills an empty voice
    /// from its published default, and selects the new model's default (or first) voice when the TTS
    /// model or provider is changed.
    /// </summary>
    internal void RefreshSoundVoices()
    {
        var provider = Slots.SoundProvider?.Trim() ?? "";
        var catalog = Providers.Row(provider)?.SoundCatalog ?? Array.Empty<ModelListing>();
        var id = Slots.SoundModel?.Trim() ?? "";
        var modelChanged = lastSoundModel is not null &&
                           (!string.Equals(id, lastSoundModel, StringComparison.OrdinalIgnoreCase) ||
                            !ProviderConfig.SameName(provider, lastSoundProvider));
        lastSoundModel = id;
        lastSoundProvider = provider;

        var listing = id.Length > 0
            ? catalog.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase))
            : null;

        var declared = listing?.Voices is { Count: > 0 } v ? v : null;
        var detected = listing?.DefaultVoice?.Trim();
        if (declared is not null && detected is { Length: > 0 } &&
            !declared.Contains(detected, StringComparer.OrdinalIgnoreCase))
            detected = null;
        // Only fall back to OpenAI voices when the provider has no TTS catalog.
        var useOpenAiFallback = catalog.Count == 0;
        var wanted = declared is not null ? declared.ToList()
            : detected is { Length: > 0 } ? [detected]
            : useOpenAiFallback ? FallbackVoices.ToList()
            : [];

        if (!wanted.SequenceEqual(SoundVoices))
            SoundVoices.ReplaceAll(wanted);

        var fallback = detected is { Length: > 0 } ? detected : wanted.FirstOrDefault() ?? "";

        if (modelChanged && !loading)
        {
            SoundVoice = fallback;
            return;
        }

        // Initial load / catalog answer: fill an empty voice from the published default, or replace one
        // that is invalid for the loaded model.
        var current = SoundVoice?.Trim() ?? "";
        if (current.Length == 0 && detected is { Length: > 0 })
            SetAutoSoundVoice(detected);
        else if (current.Length > 0 && !wanted.Contains(current, StringComparer.OrdinalIgnoreCase))
            SetAutoSoundVoice(detected is { Length: > 0 } ? detected : declared is { Count: > 0 } ? declared[0] : "");
    }

    void SetAutoSoundVoice(string value)
    {
        var wasLoading = loading;
        loading = true; // an auto-detected voice on load is not a user edit
        try { SoundVoice = value; }
        finally { loading = wasLoading; }
    }

    // ---- speech URL hints -------------------------------------------------

    /// <summary>Names the endpoint the mic button will actually post to, so the derived guess is never invisible.</summary>
    public string SpeechUrlHint
    {
        get
        {
            var typed = SpeechUrl?.Trim() ?? "";
            if (typed.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                return "Plain HTTP — the API key travels unencrypted to this endpoint.";
            var baseUrl = ProvidersViewModel.Url(Providers.Row(Slots.SpeechProvider));
            var derived = baseUrl.Length == 0 ? null : ProviderErrors.SafeUrl(() => ProviderUrls.AudioUrl(baseUrl));
            return derived is null
                ? "Empty posts to /audio/transcriptions on the provider's base URL."
                : "Empty posts to " + derived +
                  ". Set this when the chat URL has no transcription route (OpenRouter, Ollama, gateway compat paths).";
        }
    }

    partial void OnSpeechUrlChanged(string? value) => OnPropertyChanged(nameof(SpeechUrlHint));

    /// <summary>Same service for the sound button: names the endpoint the speech request will hit.</summary>
    public string SoundUrlHint
    {
        get
        {
            var typed = SoundUrl?.Trim() ?? "";
            if (typed.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                return "Plain HTTP — the API key travels unencrypted to this endpoint.";
            var baseUrl = ProvidersViewModel.Url(Providers.Row(Slots.SoundProvider));
            var derived = baseUrl.Length == 0 ? null : ProviderErrors.SafeUrl(() => ProviderUrls.SpeakUrl(baseUrl));
            return derived is null
                ? "Empty posts to /audio/speech on the provider's base URL."
                : "Empty posts to " + derived +
                  ". Set this when the chat URL has no speech route (OpenRouter, Ollama, gateway compat paths).";
        }
    }

    partial void OnSoundUrlChanged(string? value) => OnPropertyChanged(nameof(SoundUrlHint));

    // ---- save ------------------------------------------------------------

    static bool IsHttp(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == "http" || uri.Scheme == "https");

    /// <summary>Every check Save runs before persisting, in order; null when the dialog may save.</summary>
    string? Validate(IReadOnlyList<ProviderRow> rows, string? speechUrl, string? soundUrl)
    {
        var providers = new List<ProviderConfig>();
        foreach (var row in rows)
        {
            var provider = row.ToConfig();
            if (provider.BaseUrl.Length == 0)
            {
                // nothing to connect to: an untouched row is dropped, a half-typed one is an error
                if (provider.ApiKey.Length > 0 || provider.Model.Length > 0)
                    return "Every provider needs an http(s) base URL.";
                continue;
            }
            if (provider.Name.Length == 0)
                return "Every provider needs a name.";
            if (!IsHttp(provider.BaseUrl))
                return $"Provider \"{provider.Name}\" needs an http(s) base URL.";
            if (providers.Any(p => ProviderConfig.SameName(p.Name, provider.Name)))
                return $"Two providers are named \"{provider.Name}\".";
            providers.Add(provider);
        }

        if (providers.Count == 0)
            return "Add a provider first: paste its API link.";

        // the two speech overrides are pasted by hand, so they need the same check the base URLs get
        foreach (var (label, url) in new[]
                 {
                     ("Speech to text", speechUrl?.Trim() ?? ""),
                     ("Text to speech", soundUrl?.Trim() ?? ""),
                 })
        {
            if (url.Length == 0 || IsHttp(url)) continue;
            return $"{label} needs an http(s) URL, or leave it empty.";
        }

        // a slot naming a provider but no model inherits that provider's default model; a name no
        // row carries has nothing to inherit, so it is always a validation error
        foreach (var (slot, providerName, model) in new[]
                 {
                     ("Basic", Slots.BasicProvider, Slots.BasicModel),
                     ("Standard", Slots.StandardProvider, Slots.StandardModel),
                     ("Best", Slots.BestProvider, Slots.BestModel),
                 })
        {
            // an unnamed slot routes to the first provider at runtime, so it is never this error
            if (string.IsNullOrWhiteSpace(providerName) || !string.IsNullOrWhiteSpace(model)) continue;
            var connection = providers.FirstOrDefault(p => ProviderConfig.SameName(p.Name, providerName));
            if (connection?.Model?.Trim() is { Length: > 0 }) continue;
            return $"Pick a model for the {slot} tier.";
        }

        if (!string.IsNullOrWhiteSpace(ProxyUrl) && !ProviderHttp.TryParseProxyUri(ProxyUrl, out _))
            return "HTTP proxy must be a valid http(s) or socks5 URL, or leave it empty.";

        foreach (var header in CustomHeaders)
        {
            var name = header.Name?.Trim() ?? "";
            var value = header.Value ?? "";
            if (name.Length == 0)
            {
                if (value.Length > 0) return "Every custom header needs a name.";
                continue;
            }
            if (!ProviderHttp.IsValidCustomHeader(name, value))
                return $"Invalid custom header \"{name}\".";
        }

        return null;
    }

    /// <summary>Records the release the user chose to ignore, so the launch check stays quiet until a newer one.</summary>
    internal void IgnoreUpdate(string tag) =>
        settingsService.TryMutate(s => s.IgnoredUpdateTag = tag, "Could not save the ignored update: ", null);

    [RelayCommand]
    void Save()
    {
        var error = Validate(Providers.Rows, SpeechUrl, SoundUrl);
        if (error != null)
        {
            Say(error);
            return;
        }

        // validation passed, so every empty-base-url row is an untouched row: drop it like Save did
        var providers = Providers.Rows.Select(r => r.ToConfig()).Where(p => p.BaseUrl.Length > 0).ToList();

        var settings = settingsService.Settings;
        settings.Providers = providers;
        settings.BasicModel = Slots.BasicModel?.Trim() ?? "";
        settings.StandardModel = Slots.StandardModel?.Trim() ?? "";
        settings.BestModel = Slots.BestModel?.Trim() ?? "";
        settings.BasicProvider = Known(Slots.BasicProvider, providers);
        settings.StandardProvider = Known(Slots.StandardProvider, providers);
        settings.BestProvider = Known(Slots.BestProvider, providers);
        settings.SpeechProvider = Known(Slots.SpeechProvider, providers);
        settings.SoundProvider = Known(Slots.SoundProvider, providers);
        settings.SpeechModel = Slots.SpeechModel?.Trim() ?? "";
        settings.SpeechUrl = SpeechUrl?.Trim() ?? "";
        settings.SoundModel = Slots.SoundModel?.Trim() ?? "";
        settings.SoundVoice = SoundVoice?.Trim() ?? "";
        settings.SoundUrl = SoundUrl?.Trim() ?? "";
        settings.SpeechPricePerMinute = (double)SpeechPricePerMinute;
        settings.SoundPricePerMChars = (double)SoundPricePerMChars;
        settings.CacheSound = CacheSound;
        settings.SoundCacheEntries = (int)SoundCacheEntries;
        settings.ReasoningEffort = Slots.ReasoningEffort?.Trim() ?? "";
        settings.BasicEffort = Slots.BasicEffort?.Trim() ?? "";
        settings.StandardEffort = Slots.StandardEffort?.Trim() ?? "";
        settings.BestEffort = Slots.BestEffort?.Trim() ?? "";
        settings.Transliteration = Transliteration;
        settings.TransliterationMaxChars = (int)TransliterationMaxChars;
        settings.TransliterationOnSource = TransliterationOnSource;
        settings.SaveExtras = SaveExtras;
        settings.Options.AlternativesCount = (int)AlternativesCount;
        settings.Temperature = Math.Clamp((double)Temperature, 0.0, 2.0);
        settings.MaxTokens = LimitMaxTokens ? Math.Max(1, (int)MaxTokens) : 0;
        settings.ProxyUrl = ProxyUrl?.Trim() ?? "";
        settings.CustomHeaders = BuildCustomHeaders();
        settings.CheckUpdatesOnLaunch = About.AutoCheck;
        settings.Theme = SelectedTheme.Value;
        ThemeUi.Apply(settings.Theme);
        settings.SidebarWidth = Math.Clamp((double)SidebarWidth, AppSettings.MinSidebarWidth, AppSettings.MaxSidebarWidth);
        settings.SettingsTab = Math.Clamp(SettingsTab, 0, AppSettings.SettingsTabCount - 1);
        // the catalog price lands only at save time: Cancel leaves the live prices untouched.
        // SetPrices applies, saves and raises PricesChanged, which is what wakes the footer; the Save
        // below is then a second atomic write of the same file, cheaper than a second write path.
        try
        {
            if (Slots.HasPublishedPrices) settingsService.SetPrices(Slots.PublishedInput, Slots.PublishedOutput, onlyIfUntouched: true);
            settingsService.Save();
        }
        catch (Exception ex)
        {
            // the fields above already mutated the live settings, so the app runs on the new config
            // while the disk keeps the old file: say so, and republish the header model label the
            // way a successful write does (RefreshProviderLabel after PickModel or a closed dialog)
            Say("Running on the new settings, but saving failed: " + ex.Message);
            LabelRefreshRequested?.Invoke();
            return;
        }
        IsDirty = false;
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>A slot naming a provider that is no longer on the list falls back to the first one.</summary>
    static string Known(string? name, List<ProviderConfig> providers)
    {
        var wanted = name?.Trim() ?? "";
        if (wanted.Length == 0) return "";
        return providers.FirstOrDefault(p => ProviderConfig.SameName(p.Name, wanted))?.Name ?? "";
    }

    [RelayCommand]
    void Cancel() => CloseRequested?.Invoke(this, EventArgs.Empty);

    // bounds for the sidebar width input; the main window's splitter clamps to the same consts
    public decimal SidebarWidthMin => (decimal)AppSettings.MinSidebarWidth;
    public decimal SidebarWidthMax => (decimal)AppSettings.MaxSidebarWidth;

    /// <summary>Display tab: put the history sidebar width field back to the default.</summary>
    [RelayCommand]
    void ResetSidebarWidth() => SidebarWidth = (decimal)AppSettings.DefaultSidebarWidth;

    /// <summary>Models tab: put the translation temperature back to the default (0.2).</summary>
    [RelayCommand]
    void ResetTemperature() => Temperature = 0.2m;

    [RelayCommand]
    void AddCustomHeader() => CustomHeaders.Add(new CustomHeaderRow(this, "", ""));

    internal void RemoveCustomHeader(CustomHeaderRow row) => CustomHeaders.Remove(row);

    internal List<CustomHeader> BuildCustomHeaders() => CustomHeaders
        .Select(h => new CustomHeader { Name = h.Name?.Trim() ?? "", Value = h.Value ?? "" })
        .Where(h => h.Name.Length > 0)
        .ToList();

    public void Dispose()
    {
        Providers.CancelPending();
        Glossary.Dispose();
    }
}
