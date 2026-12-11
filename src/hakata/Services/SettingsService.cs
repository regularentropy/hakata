using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using Hakata.Infrastructure;
using Hakata.Models;

namespace Hakata.Services;

/// <summary>
/// The only writer of settings.json. Save points, and nothing else: main window close, settings
/// dialog save (theme included), the theme toggle, preset edits and an auto-filled price.
/// </summary>
public sealed class SettingsService
{
    public AppSettings Settings { get; }

    // captured at construction: a hot profile swap re-points AppSettings.Dir, but this instance
    // must keep writing the profile's settings.json it was built for, never the new profile's
    readonly string dir = AppSettings.Dir;
    readonly string filePath = AppSettings.FilePath;
    readonly string cachePath;
    readonly Lock cacheLock = new();
    readonly Dictionary<(string Url, string KeyHash), CachedCatalogs> catalogCache = new();
    bool cacheLoaded;
    byte[]? dek;

    internal static readonly TimeSpan CatalogCacheTtl = TimeSpan.FromHours(24);
    const long MaxCatalogCacheBytes = 16L * 1024 * 1024;
    const int MaxCatalogCacheEntries = 32;

    internal sealed record CachedCatalogs(
        IReadOnlyList<ModelListing> Chat,
        IReadOnlyList<ModelListing> Speech,
        IReadOnlyList<ModelListing> Sound,
        DateTimeOffset FetchedAtUtc)
    {
        internal bool IsFresh(DateTimeOffset now) => now - FetchedAtUtc < CatalogCacheTtl;
    }

    sealed class DiskCatalogCache
    {
        public int Version { get; set; } = 1;
        public List<DiskCatalogEntry> Entries { get; set; } = [];
    }

    sealed class DiskCatalogEntry
    {
        public string Url { get; set; } = "";
        public string KeyHash { get; set; } = "";
        public DateTimeOffset FetchedAtUtc { get; set; }
        public List<ModelListing> Chat { get; set; } = [];
        public List<ModelListing> Speech { get; set; } = [];
        public List<ModelListing> Sound { get; set; } = [];
    }

    public SettingsService(AppSettings settings) : this(settings, dek: null) { }

    internal SettingsService(AppSettings settings, byte[]? dek)
    {
        Settings = settings;
        this.dek = dek;
        cachePath = Path.Combine(dir, "models-cache.json");
    }

    internal CachedCatalogs? GetCachedCatalogs(string url, string apiKey)
    {
        var key = (NormalizeCacheUrl(url), HashKey(apiKey));
        lock (cacheLock)
        {
            EnsureDiskCacheLoadedLocked();
            return catalogCache.TryGetValue(key, out var cached) ? cached : null;
        }
    }

    internal void SetCachedCatalogs(string url, string apiKey, CachedCatalogs catalogs)
    {
        var key = (NormalizeCacheUrl(url), HashKey(apiKey));
        lock (cacheLock)
        {
            EnsureDiskCacheLoadedLocked();
            catalogCache[key] = catalogs;
        }
        SaveDiskCache();
    }

    static string NormalizeCacheUrl(string url) => url.Trim().TrimEnd('/');

    static string HashKey(string apiKey) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(apiKey.Trim())));

    void EnsureDiskCacheLoadedLocked()
    {
        if (cacheLoaded) return;
        cacheLoaded = true;
        if (!File.Exists(cachePath)) return;
        try
        {
            var bytes = StoreFile.ReadAllBytesCapped(cachePath, MaxCatalogCacheBytes);
            var disk = JsonSerializer.Deserialize<DiskCatalogCache>(bytes, AppJson.Options);
            if (disk?.Entries is null) return;
            foreach (var entry in disk.Entries)
            {
                if (string.IsNullOrWhiteSpace(entry.Url)) continue;
                var key = (NormalizeCacheUrl(entry.Url), entry.KeyHash ?? "");
                catalogCache[key] = new CachedCatalogs(
                    entry.Chat ?? [],
                    entry.Speech ?? [],
                    entry.Sound ?? [],
                    entry.FetchedAtUtc);
            }
        }
        catch (Exception)
        {
            // A corrupt or unreadable cache is ignored and rebuilt on the next fetch.
        }
    }

    void SaveDiskCache()
    {
        if (Settings.PersistenceDisabled || !Directory.Exists(dir)) return;
        try
        {
            List<DiskCatalogEntry> entries;
            lock (cacheLock)
            {
                entries = catalogCache
                    .OrderByDescending(kv => kv.Value.FetchedAtUtc)
                    .Take(MaxCatalogCacheEntries)
                    .Select(kv => new DiskCatalogEntry
                    {
                        Url = kv.Key.Url,
                        KeyHash = kv.Key.KeyHash,
                        FetchedAtUtc = kv.Value.FetchedAtUtc,
                        Chat = kv.Value.Chat.ToList(),
                        Speech = kv.Value.Speech.ToList(),
                        Sound = kv.Value.Sound.ToList(),
                    })
                    .ToList();
            }
            var payload = new DiskCatalogCache
            {
                Version = 1,
                Entries = entries,
            };
            var json = JsonSerializer.SerializeToUtf8Bytes(payload, AppJson.Options);
            StoreFile.WriteAtomic(cachePath, tmp => StoreFile.WriteRestrictedBytes(tmp, json));
            StoreFile.RestrictFile(cachePath);
        }
        catch (Exception)
        {
            // Cache persistence is best-effort and must never interrupt settings usage.
        }
    }

    internal void AdoptKey(byte[] key) => dek = key;

    /// <summary>Encrypts a legacy plaintext settings.json in <paramref name="profileDir"/> if present
    /// (no-op when missing, already encrypted, or unreadable).</summary>
    internal static void EncryptPlaintextIfPresent(string profileDir, byte[] key)
    {
        var path = Path.Combine(profileDir, "settings.json");
        try
        {
            if (!File.Exists(path) || HistoryCrypto.IsEncryptedAt(path)) return;
            var bytes = StoreFile.ReadAllBytesCapped(path, StoreFile.MaxStoreBytes);
            var settings = JsonSerializer.Deserialize<AppSettings>(bytes, AppJson.Options);
            if (settings is null) return;
            Normalize(settings);
            WriteEncrypted(path, key, settings);
        }
        catch (Exception)
        {
            // leave unreadable or locked files untouched
        }
    }

    public static AppSettings Load() => Load(dek: null);

    internal static AppSettings Load(byte[]? dek)
    {
        // a data root this user cannot write may be owned by another local user: never read a
        // planted settings.json from it (Program.Main refuses such a root at startup; this guards
        // every direct load) — defaults plus a notice, and nothing is ever written back
        if (StoreFile.DirNotWritableByCurrentUser(AppSettings.Dir))
            return new AppSettings
            {
                PersistenceDisabled = true,
                RecoveryNotice = $"the data directory {AppSettings.Dir} is not writable by this user (owned by someone else?); using defaults, changes are not saved",
            };
        if (!File.Exists(AppSettings.FilePath)) return FreshInstall();
        try
        {
            // settings.json is KB-scale; a huge one is refused before it is read, and the
            // transient posture below keeps it untouched (writing disabled this run)
            var bytes = StoreFile.ReadAllBytesCapped(AppSettings.FilePath, StoreFile.MaxStoreBytes);
            var keyRead = dek is not null
                ? new HistoryCrypto.KeyRead(HistoryCrypto.KeyKind.Machine, dek)
                : HistoryCrypto.ReadKey(AppSettings.Dir);

            if (HistoryCrypto.IsEncrypted(bytes))
            {
                var key = dek ?? (keyRead.Kind == HistoryCrypto.KeyKind.Machine ? keyRead.Dek : null);
                if (key is null)
                {
                    return new AppSettings
                    {
                        PersistenceDisabled = true,
                        RecoveryNotice = keyRead.Kind == HistoryCrypto.KeyKind.Password
                            ? "settings.json is password-protected — unlock the profile to load it"
                            : "settings.json is encrypted but history.key could not be read (another user or machine); changes are not saved this run",
                    };
                }
                try
                {
                    bytes = HistoryCrypto.Decrypt(key, bytes);
                }
                catch (CryptographicException)
                {
                    return new AppSettings
                    {
                        PersistenceDisabled = true,
                        RecoveryNotice = "settings.json does not match history.key (replaced key file or moved store); changes are not saved this run",
                    };
                }
                var encryptedSettings = JsonSerializer.Deserialize<AppSettings>(bytes, AppJson.Options) ?? Corrupt();
                Normalize(encryptedSettings);
                StoreFile.RestrictFile(AppSettings.FilePath);
                return encryptedSettings;
            }

            // legacy plaintext settings.json: load seamlessly and migrate in-place to encrypted storage
            var settings = JsonSerializer.Deserialize<AppSettings>(bytes, AppJson.Options) ?? Corrupt();
            Normalize(settings);
            StoreFile.RestrictFile(AppSettings.FilePath);
            if (!settings.PersistenceDisabled)
            {
                try
                {
                    var key = dek ?? (keyRead.Kind == HistoryCrypto.KeyKind.Machine
                        ? keyRead.Dek
                        : keyRead.Kind == HistoryCrypto.KeyKind.Missing
                            ? HistoryCrypto.LoadOrCreateKey(AppSettings.Dir)
                            : null);
                    if (key is not null)
                        WriteEncrypted(AppSettings.FilePath, key, settings);
                }
                catch (Exception)
                {
                    // read-only or locked file during silent migration: keep loaded settings for this run
                }
            }
            return settings;
        }
        catch (JsonException)
        {
            return Corrupt();
        }
        catch (Exception)
        {
            // locked or denied right now: the file is the user's, so it stays untouched and
            // writing is disabled for this run instead of overwriting it with defaults
            return Transient();
        }
    }

    /// <summary>Issue #0015: a valid file can still carry null graphs; normalize so consumers cannot NRE.</summary>
    internal static void Normalize(AppSettings settings)
    {
        settings.Providers ??= [];
        settings.Providers.RemoveAll(p => p is null);
        foreach (var provider in settings.Providers)
        {
            provider.Name ??= "";
            provider.BaseUrl ??= "";
            provider.Model ??= "";
            provider.ExtraModels ??= [];
            provider.ExtraModels = provider.ExtraModels.Where(m => !string.IsNullOrWhiteSpace(m))
                .Select(m => m.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
        settings.Options ??= new TranslationOptions();
        settings.Options.Context ??= "";
        settings.Options.Preset ??= "";
        // nameless presets cannot be shown in the picker and are dropped here
        settings.Options.Presets.RemoveAll(p => p is null || string.IsNullOrWhiteSpace(p.Name));
        foreach (var preset in settings.Options.Presets)
        {
            if (string.IsNullOrEmpty(preset.Id)) preset.Id = Guid.NewGuid().ToString("n");
            preset.Context ??= "";
        }
        // a preset deleted since the last save leaves a dangling id here: clear it
        settings.Options.Preset = settings.Options.ActivePreset?.Id ?? "";
        // glossary entries without a source term (or TranslateAs without a target) are dropped here
        settings.Options.Glossary.RemoveAll(g =>
            g is null || string.IsNullOrWhiteSpace(g.Source) ||
            (g.Kind == GlossaryRuleKind.TranslateAs && string.IsNullOrWhiteSpace(g.Target)));
        foreach (var entry in settings.Options.Glossary)
        {
            if (string.IsNullOrEmpty(entry.Id)) entry.Id = Guid.NewGuid().ToString("n");
            if (!Enum.IsDefined(entry.Kind)) entry.Kind = GlossaryRuleKind.TranslateAs;
            entry.Source = entry.Source.Trim();
            entry.Target = entry.Kind == GlossaryRuleKind.DoNotTranslate ? "" : entry.Target.Trim();
            entry.From = NormalizeGlossaryLang(entry.From);
            entry.To = NormalizeGlossaryLang(entry.To);
        }
        // null strings in hand-edited json must not NRE consumers
        settings.BasicModel ??= "";
        settings.StandardModel ??= "";
        settings.BestModel ??= "";
        settings.BasicProvider ??= "";
        settings.StandardProvider ??= "";
        settings.BestProvider ??= "";
        settings.SpeechProvider ??= "";
        settings.SoundProvider ??= "";
        settings.SpeechModel ??= "";
        settings.SpeechUrl ??= "";
        settings.SoundModel ??= "";
        settings.SoundVoice ??= "";
        settings.SoundUrl ??= "";
        settings.ReasoningEffort ??= "";
        settings.BasicEffort ??= "";
        settings.StandardEffort ??= "";
        settings.BestEffort ??= "";
        settings.IgnoredUpdateTag ??= "";
        if (string.IsNullOrWhiteSpace(settings.SourceLang)) settings.SourceLang = "auto";
        if (string.IsNullOrWhiteSpace(settings.TargetLang)) settings.TargetLang = "en";
        // hand-edited json must not carry an undefined tier/theme or absurd geometry/prices into the run
        if (!Enum.IsDefined(settings.Tier)) settings.Tier = QualityTier.Standard;
        if (!Enum.IsDefined(settings.Theme)) settings.Theme = ThemeMode.System;
        settings.InputPricePerMTok = SanitizePrice(settings.InputPricePerMTok);
        settings.OutputPricePerMTok = SanitizePrice(settings.OutputPricePerMTok);
        settings.SpeechPricePerMinute = SanitizePrice(settings.SpeechPricePerMinute);
        settings.SoundPricePerMChars = SanitizePrice(settings.SoundPricePerMChars);
        settings.SoundCacheEntries = Math.Max(0, settings.SoundCacheEntries);
        settings.TransliterationMaxChars = Math.Max(0, settings.TransliterationMaxChars);
        if (!double.IsFinite(settings.Temperature)) settings.Temperature = AppSettings.DefaultTemperature;
        settings.Temperature = Math.Clamp(settings.Temperature, 0.0, 2.0);
        settings.MaxTokens = Math.Max(0, settings.MaxTokens);
        settings.ProxyUrl = settings.ProxyUrl?.Trim() ?? "";
        settings.CustomHeaders ??= [];
        settings.CustomHeaders.RemoveAll(h => h is null || string.IsNullOrWhiteSpace(h.Name));
        foreach (var header in settings.CustomHeaders)
        {
            header.Name = header.Name.Trim();
            header.Value = header.Value ?? "";
        }
        if (!double.IsFinite(settings.SidebarWidth)) settings.SidebarWidth = AppSettings.DefaultSidebarWidth;
        settings.SidebarWidth = Math.Clamp(settings.SidebarWidth, AppSettings.MinSidebarWidth, AppSettings.MaxSidebarWidth);
        if (!double.IsFinite(settings.WindowWidth) || settings.WindowWidth <= 0) settings.WindowWidth = 1040;
        if (!double.IsFinite(settings.WindowHeight) || settings.WindowHeight <= 0) settings.WindowHeight = 700;
        settings.SettingsTab = Math.Clamp(settings.SettingsTab, 0, AppSettings.SettingsTabCount - 1);
    }

    static string NormalizeGlossaryLang(string? iso)
    {
        var trimmed = iso?.Trim() ?? "";
        return trimmed is "auto" or "*" ? "" : trimmed;
    }

    static double SanitizePrice(double value) =>
        double.IsFinite(value) && value > 0 ? Math.Min(value, 1_000_000_000d) : 0;

    /// <summary>A first start seeds four deletable presets so the picker is not empty; they are ordinary
    /// presets and land in settings.json on the first save like anything else. A file that exists — even
    /// without presets — is never seeded.</summary>
    static AppSettings FreshInstall()
    {
        var settings = new AppSettings();
        settings.Options.Presets.AddRange(
        [
            new TranslationPreset
            {
                Name = "In-game chat",
                Context = "Short player chat in an online game, where slang, abbreviations and missing punctuation are normal.",
                Formality = Formality.Informal,
                Complexity = Complexity.Simple,
            },
            new TranslationPreset
            {
                Name = "Legal contract",
                Context = "A legal contract, where defined terms and clause numbering must stay exactly as written.",
                Formality = Formality.Formal,
                Complexity = Complexity.Complex,
                Style = Style.Literal,
            },
            new TranslationPreset
            {
                Name = "Academic abstract",
                Context = "An academic abstract, where the terminology must stay precise and the argument intact.",
                Formality = Formality.Formal,
                Complexity = Complexity.Complex,
            },
            new TranslationPreset
            {
                Name = "Customer support reply",
                Context = "A customer support reply, which should be friendly, clear and answer the question directly.",
                Formality = Formality.Formal,
                Complexity = Complexity.Simple,
            },
        ]);
        return settings;
    }

    static AppSettings Corrupt()
    {
        var settings = new AppSettings();
        settings.RecoveryNotice = StoreFile.MoveAside(AppSettings.FilePath, ".bad") is { } name
            ? $"settings.json was not readable and was kept as {name}"
            : "settings.json was not readable and could not be kept";
        return settings;
    }

    static AppSettings Transient()
    {
        var settings = new AppSettings
        {
            PersistenceDisabled = true,
            RecoveryNotice = "settings.json could not be read (locked or denied); changes are not saved this run",
        };
        return settings;
    }

    public void Save()
    {
        if (Settings.PersistenceDisabled) return; // a store this run could not read is never overwritten
        Directory.CreateDirectory(dir);
        StoreFile.RestrictDir(dir);
        dek ??= HistoryCrypto.LoadOrCreateKey(dir);
        if (dek is null)
            throw new InvalidOperationException("profile key is locked or unreadable");
        // write beside the file and rename, so a crash mid-save cannot truncate settings.json
        WriteEncrypted(filePath, dek, Settings);
        if (catalogCache.Count > 0 && !File.Exists(cachePath)) SaveDiskCache();
    }

    internal static void WriteEncryptedSettings(string path, byte[] key, AppSettings settings) =>
        WriteEncrypted(path, key, settings);

    static void WriteEncrypted(string path, byte[] key, AppSettings settings)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(settings, AppJson.Options);
        var encrypted = HistoryCrypto.Encrypt(key, plain);
        StoreFile.WriteAtomic(path, tmp => StoreFile.WriteRestrictedBytes(tmp, encrypted));
        StoreFile.RestrictFile(path);
    }

    /// <summary>Raised after a price write lands, so the cost label and the price flyout re-read it.</summary>
    public event Action? PricesChanged;

    /// <summary>
    /// The only way a price changes outside the settings dialog: apply both, save, tell the bindings.
    /// A view model guarding a value it does not own is what shipped #0068/#0069.
    /// </summary>
    public void SetPrices(double input, double output, bool onlyIfUntouched = false)
    {
        // a pair the user typed wins over a published one
        if (onlyIfUntouched && (Settings.InputPricePerMTok > 0 || Settings.OutputPricePerMTok > 0)) return;
        if (Settings.InputPricePerMTok == input && Settings.OutputPricePerMTok == output) return;
        Settings.InputPricePerMTok = input;
        Settings.OutputPricePerMTok = output;
        Save();
        PricesChanged?.Invoke();
    }

    /// <summary>Sets prices without throwing if saving to disk fails.</summary>
    public bool TrySetPrices(double input, double output, bool onlyIfUntouched = false)
    {
        try
        {
            SetPrices(input, output, onlyIfUntouched);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Applies a live setting and saves it in the same step, so a toggle cannot forget the
    /// save. Window geometry and the settings dialog keep writing directly: they save once, on purpose.</summary>
    public void Mutate(Action<AppSettings> apply)
    {
        apply(Settings);
        Save();
    }

    /// <summary>The one swallow-and-report around a settings write: a failed save (locked file, full
    /// disk) is reported through the caller's status line, never thrown out of a setter or command.
    /// A store this run could not read (<see cref="AppSettings.PersistenceDisabled"/>) already says so
    /// in its recovery notice, so it is not reported twice.</summary>
    public void TryMutate(Action<AppSettings> apply, string couldNotSave, Action<string>? report)
    {
        try { Mutate(apply); }
        catch (Exception ex) { ReportSaveFailure(couldNotSave, ex, report); }
    }

    /// <summary>A bare save (no change to apply), reported the same way.</summary>
    public void TrySave(string couldNotSave, Action<string>? report)
    {
        try { Save(); }
        catch (Exception ex) { ReportSaveFailure(couldNotSave, ex, report); }
    }

    void ReportSaveFailure(string couldNotSave, Exception ex, Action<string>? report)
    {
        if (report is not null && !Settings.PersistenceDisabled) report(couldNotSave + ex.Message);
    }
}
