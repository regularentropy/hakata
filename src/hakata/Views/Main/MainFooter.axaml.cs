using System;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Hakata.ViewModels;

namespace Hakata.Views.Main;

public partial class MainFooter : UserControl
{
    public event EventHandler? NewRequested;
    public event EventHandler<int?>? StatusLinkRequested;

    public MainFooter()
    {
        InitializeComponent();
        Status.AddHandler(PointerPressedEvent, OnStatusPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    void OnNew(object? sender, RoutedEventArgs e) => NewRequested?.Invoke(this, EventArgs.Empty);

    void OnStatusPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is not TranslateViewModel vm || !vm.HasStatusSettingsTab) return;
        e.Handled = true;
        StatusLinkRequested?.Invoke(this, vm.StatusSettingsTab);
    }
}
