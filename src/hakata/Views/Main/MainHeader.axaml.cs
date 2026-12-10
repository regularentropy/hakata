using System;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Hakata.ViewModels;

namespace Hakata.Views.Main;

public partial class MainHeader : UserControl
{
    public event EventHandler? SettingsRequested;

    public MainHeader()
    {
        InitializeComponent();
    }

    void OnModelButtonClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is TranslateViewModel vm)
            _ = vm.LoadModelMenuAsync();
    }

    void OnModelPicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is TranslateViewModel vm && sender is Button { CommandParameter: string id })
            vm.PickModel(id);
    }

    void OnSettings(object? sender, RoutedEventArgs e) => SettingsRequested?.Invoke(this, EventArgs.Empty);
}
