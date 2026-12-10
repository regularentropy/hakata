using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Hakata.Infrastructure;
using Hakata.ViewModels;

namespace Hakata.Views.Main;

public partial class TranslationOptionsBar : UserControl
{
    internal TextBox PresetNameInput => NewPresetBox;

    public TranslationOptionsBar()
    {
        InitializeComponent();
        SourceBox.ItemFilter = FuzzyMatch.Matches;
        TargetBox.ItemFilter = FuzzyMatch.Matches;
    }

    void OnNewPresetKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || DataContext is not TranslateViewModel vm) return;
        e.Handled = true;
        if (vm.Presets.AddPresetCommand.CanExecute(null))
        {
            vm.Presets.AddPresetCommand.Execute(null);
            SavePresetButton.Flyout?.Hide();
        }
    }

    void OnSavePresetSubmit(object? sender, RoutedEventArgs e) => SavePresetButton.Flyout?.Hide();

    void OnRenamePresetSubmit(object? sender, RoutedEventArgs e) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (DataContext is TranslateViewModel vm && string.IsNullOrEmpty(vm.Presets.NewPresetName))
                SavePresetButton.Flyout?.Hide();
        });
}
