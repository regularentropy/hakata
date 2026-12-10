using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Hakata.Models;
using Hakata.Services;
using Avalonia.VisualTree;
using Hakata.Infrastructure;
using Hakata.ViewModels;

namespace Hakata.Views;

public partial class SettingsWindow : Window
{
    readonly SettingsViewModel viewModel;
    readonly History history;
    // captured at construction: a hot profile swap re-points AppSettings.Dir, but this window's
    // key-file operations belong to the profile it was opened for
    readonly string dir = AppSettings.Dir;
    bool passwordArmed;
    // set when the close comes from the Save/Cancel buttons (CloseRequested) or from an answered
    // discard prompt, so the Closing handler below never re-asks for those
    bool closeConfirmed;
    bool skipInitialActivate;
    bool isClosed;

    public SettingsWindow() : this(new SettingsViewModel(new SettingsService(new AppSettings())), new History()) { }

    public SettingsWindow(SettingsViewModel viewModel, History history)
    {
        this.viewModel = viewModel;
        this.history = history;
        InitializeComponent();
        DataContext = viewModel;
        viewModel.CloseRequested += (_, _) => { closeConfirmed = true; Close(); };
        // closing via the window chrome with unsaved edits asks first; a profile hot-swap closes
        // this window as part of the swap and must not block on a prompt
        Closing += (_, e) =>
        {
            if (closeConfirmed || !viewModel.IsDirty) return;
            if (Application.Current is App { IsSwitching: true }) return;
            e.Cancel = true;
            _ = SafeUi.Guard(ConfirmDiscardAsync);
        };
        // closing abandons the view model; its pending probe must not keep running past the dialog
        Closed += (_, _) => { isClosed = true; viewModel.Providers.CancelPending(); };
        // default button state while the key file is checked off the UI thread on Opened
        HistoryPasswordButton.Content = "Protect history with a password";
        ChangePasswordButton.IsVisible = false;
        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);

        // a click or Down opens any picker, including the provider rows a template builds; tabbing
        // through the form must not open a drop-down at every step
        PickerUi.EnableOnDemand(this);

        // the profiles tab binds straight to its child VM, like the other tabs' paths do
        ProfilesTab.DataContext = viewModel.Profiles;
        PresetsTab.DataContext = viewModel.Presets;
        AboutTab.DataContext = viewModel.About;
        // a release found on the About page opens the update window, owned by this dialog
        viewModel.About.UpdateFound += u =>
        {
            // both surfaces: the window over this dialog and the main window's header cog, which otherwise stays a plain cog until restart
            if (Owner is MainWindow main) main.ViewModel.Chrome.ShowUpdate(u.Tag);
            UpdaterWindow.ShowFor(this, u, new AppMetadata(), viewModel.IgnoreUpdate);
        };
        // first run is "Set up your provider": what the build is can wait until a provider is on file
        AboutTab.IsVisible = !viewModel.IsFirstRun;
        // profiles can change while the dialog is closed (another instance, the picker): reload on
        // open and on subsequent activations off the UI thread; skip the initial Activated that
        // immediately follows Opened so the first open doesn't probe twice
        Opened += (_, _) =>
        {
            skipInitialActivate = true;
            _ = SafeUi.Guard(OnOpenedAsync);
        };
        Activated += (_, _) =>
        {
            if (skipInitialActivate) { skipInitialActivate = false; return; }
            _ = SafeUi.Guard(viewModel.Profiles.RefreshAsync);
        };

        // first run: the empty provider row is there to be typed into, so put the caret in it
        if (viewModel.IsFirstRun) Opened += (_, _) => FirstProviderField()?.Focus();
    }

    /// <summary>Loads the key-file protection state and profile list off the UI thread after the window opens.</summary>
    async Task OnOpenedAsync()
    {
        var keyCheck = Task.Run(() =>
        {
            try { return HistoryCrypto.IsPasswordKeyFile(dir); }
            catch (Exception) { return false; }
        });
        var profilesTask = viewModel.Profiles.RefreshAsync();
        var isPassword = await keyCheck;
        if (!isClosed)
        {
            HistoryPasswordButton.Content = isPassword
                ? "Remove password protection"
                : "Protect history with a password";
            ChangePasswordButton.IsVisible = isPassword;
        }
        await profilesTask;
    }

    /// <summary>The X was clicked with unsaved edits: offer to discard them, then close for real.</summary>
    async Task ConfirmDiscardAsync()
    {
        var discard = await ConfirmWindow.AskAsync(this, "Discard changes?",
            "Settings were edited but not saved. Close without saving?", "Discard");
        if (discard)
        {
            closeConfirmed = true;
            Close();
        }
    }

    /// <summary>Set wraps the existing data key with a password (the stored translations are not
    /// re-encrypted); remove rewrites the key file machine-bound. Removing asks once, since it
    /// downgrades protection silently otherwise.</summary>
    async void OnHistoryPassword(object? sender, RoutedEventArgs e)
    {
        await SafeUi.Guard(async () =>
        {
            var keyPath = HistoryCrypto.KeyPath(dir);
            var isPassword = HistoryCrypto.IsPasswordKeyFile(dir);
            if (isPassword)
            {
                if (!passwordArmed)
                {
                    passwordArmed = true;
                    HistoryPasswordButton.Content = "Click again to remove the password";
                    return;
                }
                passwordArmed = false;
                var dek = DataKeyOrLoad();
                if (dek is null)
                {
                    viewModel.Say("The history is locked — unlock it at startup first");
                    return;
                }
                WriteKeyFile(keyPath, HistoryCrypto.MachineKeyFileBytes(dek));
                HistoryPasswordButton.Content = "Protect history with a password";
                ChangePasswordButton.IsVisible = false;
                return;
            }
            var password = await PasswordWindow.PromptSetAsync(this);
            if (password is null) return;
            var key = DataKeyOrLoad();
            if (key is null)
            {
                viewModel.Say("Could not read the history key");
                return;
            }
            WriteKeyFile(keyPath, Encoding.UTF8.GetBytes(HistoryCrypto.WrapPassword(key, password)));
            history.AdoptKey(key);
            HistoryPasswordButton.Content = "Remove password protection";
            ChangePasswordButton.IsVisible = true;
        });
    }

    /// <summary>Change re-wraps the same data key with a new password (the stored translations are
    /// not re-encrypted). When the store is still locked, the current password is verified first.</summary>
    async void OnChangePassword(object? sender, RoutedEventArgs e)
    {
        await SafeUi.Guard(async () =>
        {
            var keyPath = HistoryCrypto.KeyPath(dir);
            if (!HistoryCrypto.IsPasswordKeyFile(dir)) return;
            var dek = history.DataKey;
            if (dek is null)
            {
                var current = await PasswordWindow.PromptUnlockAsync(this,
                    pw => HistoryCrypto.UnwrapPassword(StoreFile.ReadAllTextCapped(keyPath, StoreFile.MaxStoreBytes), pw) is not null);
                if (current is null) return;
                dek = HistoryCrypto.UnwrapPassword(StoreFile.ReadAllTextCapped(keyPath, StoreFile.MaxStoreBytes), current);
            }
            if (dek is null) { viewModel.Say("Could not read the history key"); return; }
            var password = await PasswordWindow.PromptSetAsync(this);
            if (password is null) return;
            WriteKeyFile(keyPath, Encoding.UTF8.GetBytes(HistoryCrypto.WrapPassword(dek, password)));
            passwordArmed = false;
            HistoryPasswordButton.Content = "Remove password protection";
        });
    }

    /// <summary>The unlocked data key, loading or creating the key file when the store is still locked; null when neither works.</summary>
    byte[]? DataKeyOrLoad() => history.DataKey ?? HistoryCrypto.LoadOrCreateKey(dir);

    /// <summary>tmp + rename for history.key: a crash mid-write leaves the previous key file intact
    /// instead of an unreadable one, and the tmp is 0600 off Windows before any byte lands.</summary>
    static void WriteKeyFile(string keyPath, byte[] bytes)
    {
        StoreFile.WriteAtomic(keyPath, tmp => StoreFile.WriteRestrictedBytes(tmp, bytes));
        StoreFile.RestrictFile(keyPath);
    }

    /// <summary>Export writes the presets as JSON; import merges only names or ids not on file yet.
    /// Both report through the footer status line as confirmations — muted, not the red error.</summary>
    async void OnPresetsExport(object? sender, RoutedEventArgs e) =>
        await SafeUi.Guard(async () =>
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Export presets",
                SuggestedFileName = "hakata-presets.json",
                DefaultExtension = "json",
                FileTypeChoices = [new FilePickerFileType("Presets") { Patterns = ["*.json"] }]
            });
            if (file is null) return;
            await using var stream = await file.OpenWriteAsync();
            using var writer = new StreamWriter(stream, new UTF8Encoding(false));
            await writer.WriteAsync(viewModel.Presets.ToJson());
            viewModel.Say($"Saved {file.Name}", error: false);
        });

    async void OnPresetsImport(object? sender, RoutedEventArgs e) =>
        await SafeUi.Guard(async () =>
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Import presets",
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("Presets") { Patterns = ["*.json"] }]
            });
            var file = files.FirstOrDefault();
            if (file is null) return;
            var localPath = file.TryGetLocalPath();
            // a preset file is KB-scale; an oversized one is refused before it is read whole
            string text;
            if (localPath is not null)
            {
                text = await StoreFile.ReadAllTextCappedAsync(localPath, StoreFile.MaxStoreBytes);
            }
            else
            {
                await using var stream = await file.OpenReadAsync();
                text = await StoreFile.ReadAllTextCappedAsync(stream, StoreFile.MaxStoreBytes);
            }
            var added = viewModel.Presets.MergeJson(text);
            viewModel.Say(added > 0 ? $"Added {added} preset{(added == 1 ? "" : "s")}" : "No new presets in that file", error: false);
        });

    /// <summary>Double-clicking a profile row switches to it, like Open in the startup picker.</summary>
    void OnProfileDoubleTapped(object? sender, TappedEventArgs e)
    {
        var profiles = viewModel.Profiles;
        if (profiles.Selected is { IsRunning: false } && profiles.SwitchCommand.CanExecute(null))
            profiles.SwitchCommand.Execute(null);
    }

    /// <summary>The name field of the first provider row, through the item container the list built for it.</summary>
    TextBox? FirstProviderField() =>
        ProviderList.GetVisualDescendants().OfType<TextBox>().FirstOrDefault();

    /// <summary>Esc cancels; Enter saves except inside a picker, a button, or a multi-line text box.</summary>
    void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            viewModel.CancelCommand.Execute(null);
            return;
        }

        if (e.Key != Key.Enter) return;
        if (FocusManager?.GetFocusedElement() is Visual focused)
        {
            if (focused.FindAncestorOfType<AutoCompleteBox>(includeSelf: true) is not null ||
                focused.FindAncestorOfType<Button>(includeSelf: true) is not null)
                return;
            if (focused.FindAncestorOfType<TextBox>(includeSelf: true) is { } box)
            {
                if (box.AcceptsReturn) return;
                if (ReferenceEquals(box, NewProfileNameBox))
                {
                    e.Handled = true;
                    if (viewModel.Profiles.CreateCommand.CanExecute(null))
                        viewModel.Profiles.CreateCommand.Execute(null);
                    return;
                }
                if (ReferenceEquals(box, RenameProfileNameBox))
                {
                    e.Handled = true;
                    if (viewModel.Profiles.RenameCommand.CanExecute(null))
                        viewModel.Profiles.RenameCommand.Execute(null);
                    return;
                }
                if (ReferenceEquals(box, NewPresetNameBox))
                {
                    e.Handled = true;
                    if (viewModel.Presets.AddPresetCommand.CanExecute(null))
                        viewModel.Presets.AddPresetCommand.Execute(null);
                    return;
                }
            }
        }
        e.Handled = true;
        viewModel.SaveCommand.Execute(null);
    }
}
