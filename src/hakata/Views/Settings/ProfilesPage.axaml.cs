using Avalonia.Controls;
using Avalonia.Input;
using Hakata.ViewModels;

namespace Hakata.Views.Settings;

public partial class ProfilesPage : UserControl
{
    public ProfilesPage()
    {
        InitializeComponent();
    }

    public TextBox NewProfileBox => NewProfileNameBox;
    public TextBox RenameProfileBox => RenameProfileNameBox;

    void OnProfileDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is not ProfilesViewModel profiles) return;
        if (profiles.Selected is { IsRunning: false } && profiles.SwitchCommand.CanExecute(null))
            profiles.SwitchCommand.Execute(null);
    }
}
