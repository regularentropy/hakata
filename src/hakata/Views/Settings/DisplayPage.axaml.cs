using System.Text;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Hakata.Infrastructure;
using Hakata.Services;
using Hakata.ViewModels;

namespace Hakata.Views.Settings;

public partial class DisplayPage : UserControl
{
    string dir = "";
    History? history;
    SettingsViewModel? viewModel;
    Window? owner;
    bool passwordArmed;

    public DisplayPage()
    {
        InitializeComponent();
        HistoryPasswordButton.Content = "Protect history with a password";
        ChangePasswordButton.IsVisible = false;
    }

    public void Initialize(string profileDir, History historyStore, SettingsViewModel rootVm, Window ownerWindow)
    {
        dir = profileDir;
        history = historyStore;
        viewModel = rootVm;
        owner = ownerWindow;
    }

    public void ApplyPasswordState(bool isPassword)
    {
        HistoryPasswordButton.Content = isPassword
            ? "Remove password protection"
            : "Protect history with a password";
        ChangePasswordButton.IsVisible = isPassword;
    }

    async void OnHistoryPassword(object? sender, RoutedEventArgs e)
    {
        if (history is null || viewModel is null || owner is null) return;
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
            var password = await PasswordWindow.PromptSetAsync(owner);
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

    async void OnChangePassword(object? sender, RoutedEventArgs e)
    {
        if (history is null || viewModel is null || owner is null) return;
        await SafeUi.Guard(async () =>
        {
            var keyPath = HistoryCrypto.KeyPath(dir);
            if (!HistoryCrypto.IsPasswordKeyFile(dir)) return;
            var dek = history.DataKey;
            if (dek is null)
            {
                var current = await PasswordWindow.PromptUnlockAsync(owner,
                    pw => HistoryCrypto.UnwrapPassword(StoreFile.ReadAllTextCapped(keyPath, StoreFile.MaxStoreBytes), pw) is not null);
                if (current is null) return;
                dek = HistoryCrypto.UnwrapPassword(StoreFile.ReadAllTextCapped(keyPath, StoreFile.MaxStoreBytes), current);
            }
            if (dek is null) { viewModel.Say("Could not read the history key"); return; }
            var password = await PasswordWindow.PromptSetAsync(owner);
            if (password is null) return;
            WriteKeyFile(keyPath, Encoding.UTF8.GetBytes(HistoryCrypto.WrapPassword(dek, password)));
            passwordArmed = false;
            HistoryPasswordButton.Content = "Remove password protection";
        });
    }

    byte[]? DataKeyOrLoad() => history?.DataKey ?? HistoryCrypto.LoadOrCreateKey(dir);

    static void WriteKeyFile(string keyPath, byte[] bytes)
    {
        StoreFile.WriteAtomic(keyPath, tmp => StoreFile.WriteRestrictedBytes(tmp, bytes));
        StoreFile.RestrictFile(keyPath);
    }
}
