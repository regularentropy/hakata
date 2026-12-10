using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;

namespace Hakata.Controls;

/// <summary>
/// A structured two-column setting row: title, optional description and optional help dot on the left;
/// the interactive control (<see cref="ContentControl.Content"/>) on the right.
/// </summary>
public class SettingsRow : ContentControl
{
    public static readonly StyledProperty<string?> TitleProperty =
        AvaloniaProperty.Register<SettingsRow, string?>(nameof(Title));

    public static readonly StyledProperty<string?> DescriptionProperty =
        AvaloniaProperty.Register<SettingsRow, string?>(nameof(Description));

    public static readonly StyledProperty<string?> HelpExplanationProperty =
        AvaloniaProperty.Register<SettingsRow, string?>(nameof(HelpExplanation));

    public static readonly StyledProperty<bool> ShowDividerProperty =
        AvaloniaProperty.Register<SettingsRow, bool>(nameof(ShowDivider));

    Panel? helpHost;

    static SettingsRow()
    {
        HelpExplanationProperty.Changed.AddClassHandler<SettingsRow>((row, _) => row.SyncHelpDot());
    }

    public string? Title
    {
        get => GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string? Description
    {
        get => GetValue(DescriptionProperty);
        set => SetValue(DescriptionProperty, value);
    }

    public string? HelpExplanation
    {
        get => GetValue(HelpExplanationProperty);
        set => SetValue(HelpExplanationProperty, value);
    }

    public bool ShowDivider
    {
        get => GetValue(ShowDividerProperty);
        set => SetValue(ShowDividerProperty, value);
    }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        helpHost = e.NameScope.Find<Panel>("PART_HelpHost");
        SyncHelpDot();
    }

    void SyncHelpDot()
    {
        if (helpHost is null) return;
        helpHost.Children.Clear();
        if (HelpExplanation is { Length: > 0 } text)
            helpHost.Children.Add(new HelpDot { Explanation = text });
    }
}
