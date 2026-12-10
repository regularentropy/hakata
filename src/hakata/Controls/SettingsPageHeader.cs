using Avalonia;
using Avalonia.Controls;

namespace Hakata.Controls;

/// <summary>
/// Pinned header bar at the top of a settings page: title, help dot, optional subtitle, and
/// right-aligned page actions. Template lives in App.axaml.
/// </summary>
public class SettingsPageHeader : ContentControl
{
    public static readonly StyledProperty<string?> TitleProperty =
        AvaloniaProperty.Register<SettingsPageHeader, string?>(nameof(Title));

    public static readonly StyledProperty<string?> SubtitleProperty =
        AvaloniaProperty.Register<SettingsPageHeader, string?>(nameof(Subtitle));

    public static readonly StyledProperty<string?> HelpExplanationProperty =
        AvaloniaProperty.Register<SettingsPageHeader, string?>(nameof(HelpExplanation));

    public string? Title
    {
        get => GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string? Subtitle
    {
        get => GetValue(SubtitleProperty);
        set => SetValue(SubtitleProperty, value);
    }

    public string? HelpExplanation
    {
        get => GetValue(HelpExplanationProperty);
        set => SetValue(HelpExplanationProperty, value);
    }
}
