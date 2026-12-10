using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hakata.Infrastructure;
using Hakata.Models;

namespace Hakata.ViewModels;

public sealed record ProfileMenuChoice(string Name, string Dir, bool IsCurrent, bool IsRunningElsewhere, bool IsLaunchDefault)
{
    public string Badge => IsRunningElsewhere ? "open" : IsLaunchDefault && !IsCurrent ? "default" : "";
}

/// <summary>
/// The profiles tab: the named data directories and the create / rename / delete / switch actions.
/// Switching swaps the profile in-process via App.SwitchProfileAsync — no relaunch.
/// </summary>
public sealed partial class ProfilesViewModel : Observable
{
    [ObservableProperty] private string newName = "";
    [ObservableProperty] private string renameName = "";
    [ObservableProperty] private string cloneName = "";
    [ObservableProperty] private string status = "";
    [ObservableProperty] private bool statusIsError;
    [ObservableProperty] private ProfileRow? selected;
    [ObservableProperty] private bool deleteArmed;
    [ObservableProperty] private bool passwordArmed;
    [ObservableProperty] private bool isCloning;

    public ObservableCollection<ProfileRow> Rows { get; } = [];

    public string DeleteText => DeleteArmed ? "Confirm delete" : "Delete";
    public string RemovePasswordText => PasswordArmed ? "Confirm remove" : "Remove password";

    // the armed button means "click again": the accessible name must say that, with the target profile
    public string DeleteAutomationName => DeleteArmed ? $"Delete {Selected?.Name} — click again to confirm" : "Delete profile";

    public bool HasSelected => Selected is not null;
    public string SelectedName => Selected?.Name ?? "";
    public string SelectedDir => Selected?.Dir ?? "";
    public string SelectedSubtitle => Selected?.Subtitle ?? "";
    public string SelectedHeader => Selected is { } row ? row.Name : "Selected profile";
    public bool SelectedIsProtected => Selected is { IsProtected: true };
    public bool SelectedIsUnprotected => Selected is { IsProtected: false };
    public bool CanManagePassword => Selected is { Running: false };
    public bool CanResetSelected => Selected is { IsRunning: false, Running: false, IsProtected: true };
    public bool CanCloneSelected => Selected is { Running: false };
    public bool CanSwitchSelected => Selected is { IsRunning: false, Running: false };
    public bool CanFocusSelected => Selected is { Running: true };
    public bool CanOpenNewSelected => Selected is { IsRunning: false, Running: false };
    public bool CanSetDefaultSelected => Selected is { IsLaunchDefault: false };
    public bool CanModifySelected => Selected is { IsDefault: false, IsRunning: false, Running: false };
    public bool CanDeleteSelected => CanModifySelected && Selected is { IsLaunchDefault: false };
    public bool ShowCannotModify => Selected is not null && !CanModifySelected;
    public bool ShowDeleteBlocked => CanModifySelected && Selected is { IsLaunchDefault: true };

    public string CannotModifyReason => Selected switch
    {
        { IsDefault: true } => "The built-in default profile cannot be renamed or deleted.",
        { IsRunning: true } => "Switch to another profile before renaming or deleting this one.",
        { Running: true } => "Close the other window using this profile before renaming or deleting it.",
        _ => ""
    };

    public string NewNameHint => ValidateNameHint(NewName);
    public bool HasNewNameHint => NewNameHint.Length > 0;
    public bool CanCreateNew => IsValidUnusedName(NewName);

    public string CloneNameHint => ValidateNameHint(CloneName);
    public bool HasCloneNameHint => CloneNameHint.Length > 0;
    public bool CanConfirmClone => CanCloneSelected && IsValidUnusedName(CloneName);

    string ValidateNameHint(string input)
    {
        var trimmed = input.Trim();
        if (trimmed.Length == 0) return "";
        if (Rows.Any(r => Profiles.NameEquals(r.Name, trimmed)))
            return $"'{trimmed}' already exists.";
        if (!Profiles.IsValidName(trimmed))
            return "Use 1–32 letters, numbers, spaces, '.', '_', or '-' (not 'default').";
        return "";
    }

    bool IsValidUnusedName(string input) =>
        input.Trim() is { Length: > 0 } trimmed
        && Profiles.IsValidName(trimmed)
        && !Rows.Any(r => Profiles.NameEquals(r.Name, trimmed));

    public string ProfileCountText => Rows.Count == 1 ? "1 profile" : $"{Rows.Count} profiles";

    public ProfilesViewModel() : this(refresh: true) { }

    internal ProfilesViewModel(bool refresh)
    {
        if (refresh) Refresh();
    }

    partial void OnNewNameChanged(string value)
    {
        Notify(nameof(NewNameHint));
        Notify(nameof(HasNewNameHint));
        Notify(nameof(CanCreateNew));
    }

    partial void OnCloneNameChanged(string value)
    {
        Notify(nameof(CloneNameHint));
        Notify(nameof(HasCloneNameHint));
        Notify(nameof(CanConfirmClone));
    }

    partial void OnDeleteArmedChanged(bool value)
    {
        Notify(nameof(DeleteText));
        Notify(nameof(DeleteAutomationName));
    }

    partial void OnPasswordArmedChanged(bool value) => Notify(nameof(RemovePasswordText));

    partial void OnSelectedChanged(ProfileRow? value)
    {
        // a new selection must never inherit the armed state aimed at the previous one
        DeleteArmed = false;
        PasswordArmed = false;
        IsCloning = false;
        CloneName = "";
        RenameName = value?.Name ?? ""; // the rename field starts from the row's current name
        NotifySelectedProperties();
    }

    void NotifySelectedProperties()
    {
        Notify(nameof(DeleteAutomationName));
        Notify(nameof(HasSelected));
        Notify(nameof(SelectedName));
        Notify(nameof(SelectedDir));
        Notify(nameof(SelectedSubtitle));
        Notify(nameof(SelectedHeader));
        Notify(nameof(SelectedIsProtected));
        Notify(nameof(SelectedIsUnprotected));
        Notify(nameof(CanManagePassword));
        Notify(nameof(CanResetSelected));
        Notify(nameof(CanCloneSelected));
        Notify(nameof(CanConfirmClone));
        Notify(nameof(CanSwitchSelected));
        Notify(nameof(CanFocusSelected));
        Notify(nameof(CanOpenNewSelected));
        Notify(nameof(CanSetDefaultSelected));
        Notify(nameof(CanModifySelected));
        Notify(nameof(CanDeleteSelected));
        Notify(nameof(ShowCannotModify));
        Notify(nameof(ShowDeleteBlocked));
        Notify(nameof(CannotModifyReason));
    }

    /// <summary>One status line: red only when <paramref name="error"/> (a refusal or a failed action), muted otherwise.</summary>
    internal void Say(string text, bool error = false)
    {
        Status = text;
        StatusIsError = error;
    }

    /// <summary>True (after a refusal message) while a hot profile swap is mid-flight.</summary>
    bool Switching()
    {
        // mid-swap the outgoing profile's guard is still this process's: act on nothing until it settles
        if (Application.Current is App { IsSwitching: true })
        {
            Say("A profile switch is in progress — try again in a moment", error: true);
            return true;
        }
        return false;
    }

    /// <summary>The selected row, or null (after "select a profile first") when nothing is picked.</summary>
    ProfileRow? RequireSelected(bool say = true)
    {
        var row = Selected;
        if (row is null && say) Say("Select a profile first", error: true);
        return row;
    }

    /// <summary>The three refusals Rename and Delete share: the built-in default, running here, running elsewhere.</summary>
    bool GuardRowUsable(ProfileRow row, string verb)
    {
        if (row.IsDefault) { Say($"The default profile is the built-in one and cannot be {verb}", error: true); return false; }
        if (row.IsRunning) { Say($"This instance is running in '{row.Name}' — switch to another profile first", error: true); return false; }
        if (row.Running) { Say($"'{row.Name}' is running in another instance — close it there first", error: true); return false; }
        return true;
    }

    /// <summary>Runs a profile mutation, reports the outcome, refreshes the list.</summary>
    bool Guarded(Action action, string? successMessage = null)
    {
        var ok = false;
        try
        {
            action();
            Say(successMessage ?? "");
            ok = true;
        }
        catch (Exception ex) { Say(ex.Message, error: true); }
        Refresh();
        return ok;
    }

    int refreshGeneration;

    /// <summary>Reloads the rows from disk and keeps the selection by name when it survives.</summary>
    public void Refresh()
    {
        refreshGeneration++;
        ApplyRows(BuildRows());
    }

    /// <summary>Reloads the rows off the UI thread so disk enumeration and instance probes never freeze the dialog.</summary>
    public async Task RefreshAsync()
    {
        var gen = ++refreshGeneration;
        var wanted = await Task.Run(BuildRows);
        if (gen != refreshGeneration) return;
        ApplyRows(wanted);
    }

    static List<ProfileRow> BuildRows()
    {
        var baseDir = Profiles.BaseDir;
        var entries = Profiles.List(baseDir);
        var active = Profiles.ActiveName(baseDir, entries);
        var currentDir = AppSettings.Dir;
        // "running elsewhere" = another process holds the dir's guard; this process's own guard
        // (the profile this instance runs) does not count — same probe as the picker window
        var own = Program.Guard.CurrentDir;
        return entries
            .Select(e => new ProfileRow(
                e.Name,
                e.Dir,
                e.IsDefault,
                Profiles.NameEquals(e.Name, active),
                Profiles.SameDir(e.Dir, currentDir),
                InstanceGuard.IsHeld(e.Dir) && !(own is not null && Profiles.SameDir(e.Dir, own)),
                IsPasswordProtected(e.Dir),
                Directory.Exists(e.Dir)))
            .ToList();
    }

    static bool IsPasswordProtected(string dir)
    {
        try { return HistoryCrypto.IsPasswordKeyFile(dir); }
        catch { return false; }
    }

    void ApplyRows(List<ProfileRow> wanted)
    {
        var previousName = Selected?.Name;
        // in place: a Reset would null the bound SelectedItem (#0049); records compare by value, so IndexOf matches
        CollectionSync.InPlace(Rows, wanted);
        var rebuilt = previousName is null || !wanted.Any(r => Profiles.NameEquals(r.Name, previousName));
        Selected = Rows.FirstOrDefault(r => Profiles.NameEquals(r.Name, previousName)) ?? Rows.FirstOrDefault();
        if (rebuilt) RenameName = Selected?.Name ?? ""; // the row list changed: the field must name the row that is selected now
        DeleteArmed = false;
        PasswordArmed = false;
        NotifySelectedProperties();
        Notify(nameof(NewNameHint));
        Notify(nameof(HasNewNameHint));
        Notify(nameof(CanCreateNew));
        Notify(nameof(ProfileCountText));
    }

    [RelayCommand]
    void Create()
    {
        if (Switching()) return;
        var created = NewName.Trim();
        if (Guarded(() => { Profiles.Create(Profiles.BaseDir, created); NewName = ""; }, $"Created profile '{created}'"))
            Selected = Rows.FirstOrDefault(r => Profiles.NameEquals(r.Name, created));
    }

    [RelayCommand]
    void StartClone()
    {
        if (Switching()) return;
        if (RequireSelected() is not { } row) return;
        if (row.Running)
        {
            Say($"Close the other window using '{row.Name}' before cloning it", error: true);
            return;
        }
        CloneName = SuggestCloneName(row.Name);
        IsCloning = true;
        Say("");
    }

    [RelayCommand]
    void CancelClone()
    {
        IsCloning = false;
        CloneName = "";
    }

    [RelayCommand]
    void Clone() => CloneSelectedWithKey(sourceDek: null, fallbackSourceSettings: null);

    internal bool CloneSelectedWithKey(byte[]? sourceDek, AppSettings? fallbackSourceSettings)
    {
        if (Switching()) return false;
        if (RequireSelected() is not { } row) return false;
        if (row.Running)
        {
            Say($"Close the other window using '{row.Name}' before cloning it", error: true);
            return false;
        }
        var target = CloneName.Trim();
        var ok = Guarded(
            () => Profiles.CloneSettings(Profiles.BaseDir, row.Name, target, sourceDek, fallbackSourceSettings),
            $"Cloned settings & API keys from '{row.Name}' into '{target}'");
        if (ok)
        {
            IsCloning = false;
            CloneName = "";
            Selected = Rows.FirstOrDefault(r => Profiles.NameEquals(r.Name, target));
        }
        return ok;
    }

    string SuggestCloneName(string sourceName)
    {
        var baseLabel = sourceName.Length > 24 ? sourceName[..24].TrimEnd('.', ' ') : sourceName;
        var candidate = $"{baseLabel} copy";
        if (Profiles.IsValidName(candidate) && !Rows.Any(r => Profiles.NameEquals(r.Name, candidate)))
            return candidate;
        for (var i = 2; i < 100; i++)
        {
            var suffix = $" copy {i}";
            var stemMax = Math.Max(1, 32 - suffix.Length);
            var stem = (baseLabel.Length > stemMax ? baseLabel[..stemMax] : baseLabel).TrimEnd('.', ' ');
            candidate = $"{stem}{suffix}";
            if (Profiles.IsValidName(candidate) && !Rows.Any(r => Profiles.NameEquals(r.Name, candidate)))
                return candidate;
        }
        return "";
    }

    [RelayCommand]
    void Rename()
    {
        if (Switching()) return;
        if (RequireSelected() is not { } row) return;
        if (!GuardRowUsable(row, "renamed")) return;
        var nextName = RenameName.Trim();
        if (Guarded(() => Profiles.Rename(Profiles.BaseDir, row.Name, nextName), $"Renamed '{row.Name}' to '{nextName}'"))
            Selected = Rows.FirstOrDefault(r => Profiles.NameEquals(r.Name, nextName));
    }

    [RelayCommand]
    void Delete()
    {
        if (Switching()) return;
        if (RequireSelected() is not { } row) return;
        if (!GuardRowUsable(row, "deleted")) return;
        if (row.IsLaunchDefault) { Say($"A plain launch opens '{row.Name}' — set another profile as the startup default before deleting it", error: true); return; }
        if (!DeleteArmed)
        {
            DeleteArmed = true; // the folder goes away recursively: never on one click
            Say($"Click Confirm delete again to remove '{row.Name}' and all its data");
            return;
        }
        Guarded(() => Profiles.Delete(Profiles.BaseDir, row.Name), $"Deleted profile '{row.Name}'");
    }

    [RelayCommand]
    async Task Switch()
    {
        await SwitchRowAsync(Selected);
    }

    [RelayCommand]
    async Task SwitchTo(ProfileRow? row)
    {
        if (row is null) return;
        Selected = row;
        if (row.Running)
        {
            FocusSelected();
            return;
        }
        await SwitchRowAsync(row);
    }

    async Task SwitchRowAsync(ProfileRow? row)
    {
        // the launch-default row is a valid switch target even while another profile runs:
        // switching to it is how the previous default becomes deletable
        if (row is null) return;
        if (row.IsRunning) { Say($"This window is already using '{row.Name}'", error: true); return; }
        if (Application.Current is App app)
        {
            if (app.IsSwitching) return; // a double-tap lands here while the first switch runs: no false error
            Say(""); // a previous refusal must not linger under a switch that is running now
            var ok = await app.SwitchProfileAsync(row.Name);
            if (!ok) Say("Could not switch — the profile may be open in another window, or the unlock was cancelled", error: true);
        }
        Refresh();
    }

    [RelayCommand]
    void FocusSelected()
    {
        if (RequireSelected() is not { } row) return;
        if (!row.Running) return;
        Program.RaiseInstance(row.Dir);
        Say($"Brought '{row.Name}' window to the front");
    }

    /// <summary>Makes the selected profile the one a plain launch opens (the active-profile pointer),
    /// without switching now — also fine for a profile running in another instance.</summary>
    [RelayCommand]
    void SetDefault()
    {
        if (Switching()) return;
        var row = Selected;
        if (row is null) return; // any existing profile can be the launch default, including the running one
        try
        {
            Profiles.SetActive(Profiles.BaseDir, row.Name);
            Say($"'{row.Name}' is now the startup default for plain launches");
        }
        catch (Exception ex) { Say(ex.Message, error: true); }
        Refresh();
    }

    /// <summary>Runs the selected profile in a second app instance (--profile: own mutex, pointer untouched).</summary>
    [RelayCommand]
    void OpenNew()
    {
        if (Switching()) return;
        if (RequireSelected() is not { } row) return;
        if (row.IsRunning) { Say("This window is already using that profile", error: true); return; }
        if (row.Running)
        {
            Program.RaiseInstance(row.Dir);
            Say($"Brought '{row.Name}' window to the front");
            return;
        }
        Relaunch.Self(profile: row.Name);
    }

    /// <summary>One profile as the list shows it; record equality keeps Refresh() from churning the list.
    /// IsLaunchDefault = the active-profile pointer (what a plain launch opens), IsRunning = the dir
    /// this instance uses — a row can be both, and they are deliberately separate markers.</summary>
    public sealed record ProfileRow(
        string Name,
        string Dir,
        bool IsDefault,
        bool IsLaunchDefault,
        bool IsRunning,
        bool Running,
        bool IsProtected = false,
        bool HasData = false)
    {
        public bool CanSwitch => !IsRunning && !Running;
        public bool CanFocus => Running;
        public bool IsFree => !IsRunning && !Running;

        public string Subtitle => (IsDefault, IsRunning, Running, IsLaunchDefault, IsProtected) switch
        {
            (_, true, _, _, true) => "Active in this window · Password protected",
            (_, true, _, _, false) => "Active in this window",
            (_, _, true, _, true) => "Open in another window · Password protected",
            (_, _, true, _, false) => "Open in another window",
            (true, _, _, _, true) => "Built-in workspace · Password protected",
            (true, _, _, _, false) => "Built-in workspace",
            (false, _, _, true, true) => "Opens on plain launch · Password protected",
            (false, _, _, true, false) => "Opens on plain launch",
            (false, _, _, false, true) => "Custom workspace · Password protected",
            _ => "Custom workspace",
        };
    }
}
