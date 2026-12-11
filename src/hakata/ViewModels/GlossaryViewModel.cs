using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;

namespace Hakata.ViewModels;

/// <summary>
/// Structured glossary rules: "term -> fixed translation" and "do not translate", optionally scoped
/// to a source/target language pair. Persisted per-profile in <see cref="TranslationOptions.Glossary"/>.
/// </summary>
public sealed partial class GlossaryViewModel : Observable, IDisposable
{
    readonly SettingsService settingsService;
    readonly AppSettings settings;
    readonly Action<string>? report;
    readonly Action? glossaryChanged;

    public static IReadOnlyList<LangItem> LanguageChoices { get; } =
        [new("", "Any language"), .. Languages.All.Select(l => new LangItem(l.Iso, l.Name))];

    public static IReadOnlyList<string> RuleKinds { get; } =
        ["Translate as", "Do not translate"];

    public GlossaryViewModel(SettingsService settingsService, Action<string>? report = null, Action? glossaryChanged = null)
    {
        this.settingsService = settingsService;
        this.report = report;
        this.glossaryChanged = glossaryChanged;
        settings = settingsService.Settings;
        Items = new(settings.Options.Glossary);
        foreach (var item in Items)
            item.PropertyChanged += OnEntryPropertyChanged;
        draftFrom = LanguageChoices[0];
        draftTo = LanguageChoices[0];
    }

    public ObservableCollection<GlossaryEntry> Items { get; }

    [ObservableProperty] private GlossaryEntry? selectedEntry;
    [ObservableProperty] private string draftSource = "";
    [ObservableProperty] private string draftTarget = "";
    [ObservableProperty] private int draftKindIndex;
    [ObservableProperty] private LangItem draftFrom;
    [ObservableProperty] private LangItem draftTo;
    [ObservableProperty] private bool draftCaseSensitive;
    [ObservableProperty] private bool deleteArmed;

    public bool HasEntry => SelectedEntry is not null;
    public bool IsTranslateAs => DraftKindIndex == 0;
    public string DeleteText => DeleteArmed ? "Confirm?" : "Delete";
    public string DeleteTip => DeleteArmed
        ? "Click again to delete this rule"
        : "Delete the selected rule";

    partial void OnSelectedEntryChanged(GlossaryEntry? value)
    {
        DeleteArmed = false;
        if (value is not null)
        {
            DraftSource = value.Source;
            DraftTarget = value.Target;
            DraftKindIndex = value.Kind == GlossaryRuleKind.DoNotTranslate ? 1 : 0;
            DraftFrom = FindLang(value.From);
            DraftTo = FindLang(value.To);
            DraftCaseSensitive = value.CaseSensitive;
        }
        OnPropertyChanged(nameof(HasEntry));
        UpdateEntryCommand.NotifyCanExecuteChanged();
        DeleteEntryCommand.NotifyCanExecuteChanged();
        MoveUpCommand.NotifyCanExecuteChanged();
        MoveDownCommand.NotifyCanExecuteChanged();
    }

    partial void OnDraftSourceChanged(string value)
    {
        AddEntryCommand.NotifyCanExecuteChanged();
        UpdateEntryCommand.NotifyCanExecuteChanged();
    }

    partial void OnDraftTargetChanged(string value)
    {
        AddEntryCommand.NotifyCanExecuteChanged();
        UpdateEntryCommand.NotifyCanExecuteChanged();
    }

    partial void OnDraftKindIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsTranslateAs));
        AddEntryCommand.NotifyCanExecuteChanged();
        UpdateEntryCommand.NotifyCanExecuteChanged();
    }

    partial void OnDeleteArmedChanged(bool value)
    {
        OnPropertyChanged(nameof(DeleteText));
        OnPropertyChanged(nameof(DeleteTip));
    }

    bool IsDraftValid =>
        !string.IsNullOrWhiteSpace(DraftSource) &&
        (!IsTranslateAs || !string.IsNullOrWhiteSpace(DraftTarget));

    bool CanAddEntry => IsDraftValid;
    bool CanUpdateEntry => SelectedEntry is not null && IsDraftValid;

    [RelayCommand(CanExecute = nameof(CanAddEntry))]
    void AddEntry()
    {
        var kind = DraftKindIndex == 1 ? GlossaryRuleKind.DoNotTranslate : GlossaryRuleKind.TranslateAs;
        var entry = new GlossaryEntry
        {
            Source = DraftSource.Trim(),
            Target = kind == GlossaryRuleKind.DoNotTranslate ? "" : DraftTarget.Trim(),
            Kind = kind,
            From = DraftFrom?.Iso ?? "",
            To = DraftTo?.Iso ?? "",
            CaseSensitive = DraftCaseSensitive,
            Enabled = true,
        };
        entry.PropertyChanged += OnEntryPropertyChanged;
        settings.Options.Glossary.Add(entry);
        Items.Add(entry);
        DeleteArmed = false;
        SelectedEntry = entry;
        DraftSource = "";
        DraftTarget = "";
        DraftCaseSensitive = false;
        TrySave();
    }

    [RelayCommand(CanExecute = nameof(CanUpdateEntry))]
    void UpdateEntry()
    {
        if (SelectedEntry is not { } entry) return;
        var kind = DraftKindIndex == 1 ? GlossaryRuleKind.DoNotTranslate : GlossaryRuleKind.TranslateAs;
        entry.Source = DraftSource.Trim();
        entry.Target = kind == GlossaryRuleKind.DoNotTranslate ? "" : DraftTarget.Trim();
        entry.Kind = kind;
        entry.From = DraftFrom?.Iso ?? "";
        entry.To = DraftTo?.Iso ?? "";
        entry.CaseSensitive = DraftCaseSensitive;
        DeleteArmed = false;
        TrySave();
    }

    [RelayCommand(CanExecute = nameof(HasEntry))]
    void DeleteEntry()
    {
        if (SelectedEntry is not { } entry) return;
        if (!DeleteArmed)
        {
            DeleteArmed = true;
            return;
        }
        entry.PropertyChanged -= OnEntryPropertyChanged;
        Items.Remove(entry);
        settings.Options.Glossary.Remove(entry);
        DeleteArmed = false;
        SelectedEntry = null;
        TrySave();
    }

    bool CanMoveUp => SelectedEntry is { } up && Items.IndexOf(up) > 0;

    bool CanMoveDown
    {
        get
        {
            if (SelectedEntry is not { } down) return false;
            var i = Items.IndexOf(down);
            return i >= 0 && i < Items.Count - 1;
        }
    }

    [RelayCommand(CanExecute = nameof(CanMoveUp))]
    void MoveUp() => Move(-1);

    [RelayCommand(CanExecute = nameof(CanMoveDown))]
    void MoveDown() => Move(1);

    void Move(int delta)
    {
        if (SelectedEntry is not { } entry) return;
        var from = settings.Options.Glossary.IndexOf(entry);
        var to = from + delta;
        if (from < 0 || to < 0 || to >= settings.Options.Glossary.Count) return;
        settings.Options.Glossary.RemoveAt(from);
        settings.Options.Glossary.Insert(to, entry);
        Items.Move(from, to);
        SelectedEntry = entry;
        MoveUpCommand.NotifyCanExecuteChanged();
        MoveDownCommand.NotifyCanExecuteChanged();
        TrySave();
    }

    public string ToJson() => JsonSerializer.Serialize(Items, AppJson.Options);

    /// <summary>Merges glossary rules from JSON, skipping invalid or duplicate-id entries. Returns how many were added.</summary>
    public int MergeJson(string json)
    {
        GlossaryEntry[] entries;
        try { entries = JsonSerializer.Deserialize<GlossaryEntry[]>(json, AppJson.Options) ?? []; }
        catch (JsonException) { return 0; }
        var added = 0;
        foreach (var entry in entries)
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.Source)) continue;
            if (!Enum.IsDefined(entry.Kind)) entry.Kind = GlossaryRuleKind.TranslateAs;
            if (entry.Kind == GlossaryRuleKind.TranslateAs && string.IsNullOrWhiteSpace(entry.Target)) continue;
            if (entry.Id.Length > 0 && settings.Options.Glossary.Any(g => g.Id == entry.Id)) continue;
            if (entry.Id.Length == 0) entry.Id = Guid.NewGuid().ToString("n");
            entry.Source = entry.Source.Trim();
            entry.Target = entry.Kind == GlossaryRuleKind.DoNotTranslate ? "" : entry.Target.Trim();
            entry.From = entry.From?.Trim() is "auto" or "*" or null ? "" : entry.From.Trim();
            entry.To = entry.To?.Trim() is "auto" or "*" or null ? "" : entry.To.Trim();
            entry.PropertyChanged += OnEntryPropertyChanged;
            settings.Options.Glossary.Add(entry);
            Items.Add(entry);
            added++;
        }
        if (added > 0) TrySave();
        return added;
    }

    void OnEntryPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(GlossaryEntry.Enabled))
            TrySave();
    }

    static LangItem FindLang(string? iso)
    {
        var code = iso?.Trim() ?? "";
        if (code.Length == 0) return LanguageChoices[0];
        return LanguageChoices.FirstOrDefault(l => string.Equals(l.Iso, code, StringComparison.OrdinalIgnoreCase))
            ?? new LangItem(code, Languages.NameOf(code));
    }

    void TrySave()
    {
        settingsService.TrySave("Could not save glossary: ", report);
        glossaryChanged?.Invoke();
    }

    public void Dispose()
    {
        foreach (var item in Items)
            item.PropertyChanged -= OnEntryPropertyChanged;
    }
}
