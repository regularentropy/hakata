using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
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
    byte[]? dek;

    public SettingsService(AppSettings settings) : this(settings, dek: null) { }

    internal SettingsService(AppSettings settings, byte[]? dek)
    {
        Settings = settings;
        this.dek = dek;
    }

    internal void AdoptKey(byte[] key) => dek = key;

    /// <summary>Encrypts a legacy plaintext settings.json in <paramref name="profileDir"/> if present
    /// (no-op when missing, already encrypted, or unreadable).</summary>
    internal static void EncryptPlaintextIfPresent(string profileDir, byte[] key)
    {
        var path = Path.Combine(profileDir, "settings.json");
        if (!File.Exists(path) || HistoryCrypto.IsEncryptedAt(path)) return;
        try
        {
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
        // hand-edited json must not carry an undefined tier or absurd geometry into the run
        if (!Enum.IsDefined(settings.Tier)) settings.Tier = QualityTier.Standard;
        if (!double.IsFinite(settings.SidebarWidth)) settings.SidebarWidth = AppSettings.DefaultSidebarWidth;
        settings.SidebarWidth = Math.Clamp(settings.SidebarWidth, AppSettings.MinSidebarWidth, AppSettings.MaxSidebarWidth);
        if (!double.IsFinite(settings.WindowWidth) || settings.WindowWidth <= 0) settings.WindowWidth = 1040;
        if (!double.IsFinite(settings.WindowHeight) || settings.WindowHeight <= 0) settings.WindowHeight = 700;
        settings.SettingsTab = Math.Clamp(settings.SettingsTab, 0, AppSettings.SettingsTabCount - 1);
    }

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
