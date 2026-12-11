using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Hakata.Infrastructure;

namespace Hakata.Views;

/// <summary>A yes/no modal: resolves true only when the confirm button is clicked; Cancel, Esc
/// and the window X resolve false.</summary>
public partial class ConfirmWindow : Window
{
    internal readonly TaskCompletionSource<bool?> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ConfirmWindow() : this("", "", "Confirm") { }

    ConfirmWindow(string title, string message, string okText)
    {
        InitializeComponent();
        Title = title;
        TitleText.Text = title;
        MessageText.Text = message;
        OkButton.Content = okText;
    }

    void OnOk(object? sender, RoutedEventArgs e)
    {
        completion.TrySetResult(true);
        Close();
    }

    void OnCancel(object? sender, RoutedEventArgs e) => ModalUi.Cancel(this, completion);

    /// <summary>Asks a yes/no question; true only when the user confirms.</summary>
    public static async Task<bool> AskAsync(Window? owner, string title, string message, string okText = "Confirm")
    {
        var window = new ConfirmWindow(title, message, okText);
        return await ModalUi.ShowModal(window, window.completion, owner) == true;
    }
}
