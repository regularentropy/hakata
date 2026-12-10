using System;
using System.Collections.Generic;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Hakata.Services;

internal enum NoteLineKind { Blank, Paragraph, Heading, Bullet }

/// <summary>A piece of one line: plain, bold, or a link (<see cref="Url"/> set, label in <see cref="Text"/>).</summary>
internal sealed record NoteRun(string Text, bool Bold = false, string? Url = null);

internal sealed record NoteLine(NoteLineKind Kind, IReadOnlyList<NoteRun> Runs, int Level = 0, int Indent = 0);

/// <summary>
/// Turns a GitHub release body (markdown) into a small document the update window draws itself:
/// headings, bullets, bold and links, with all other markup, HTML and images dropped.
/// Nothing in the output can fetch anything.
/// </summary>
internal static partial class ReleaseNotesFormatter
{
    internal const string NoNotes = "No release notes were provided.";

    /// <summary>Upper bound for the notes (32 KB): long enough for real release notes, short enough to keep the window light.</summary>
    internal const int MaxBodyLength = 32 * 1024;

    internal static IReadOnlyList<NoteLine> Parse(string? markdown)
    {
        var fallback = new[] { new NoteLine(NoteLineKind.Paragraph, [new NoteRun(NoNotes)]) };
        if (string.IsNullOrWhiteSpace(markdown)) return fallback;

        var text = markdown.Length > MaxBodyLength ? markdown[..MaxBodyLength] : markdown;

        // control characters other than newline/tab never belong in notes
        var clean = new StringBuilder(text.Length);
        foreach (var c in text)
            if (c is '\n' or '\r' or '\t' || c >= ' ') clean.Append(c);

        text = clean.ToString().Replace("\r\n", "\n").Replace('\r', '\n');

        // a comment spans lines, so it goes before the body is split into them
        text = HtmlComment().Replace(text, string.Empty);
        text = LineBreak().Replace(text, "\n");
        // any other tag is markup only (an autolink like <https://x> is not one)
        text = HtmlTag().Replace(text, string.Empty);

        var lines = new List<NoteLine>();
        var blanks = 1; // starts at 1 so leading blank lines are dropped
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.Length == 0)
            {
                if (++blanks > 1) continue; // one blank line between blocks, never more
                lines.Add(new NoteLine(NoteLineKind.Blank, []));
                continue;
            }
            if (Rule().IsMatch(line) || Fence().IsMatch(line) || TableSeparator().IsMatch(line)) continue;
            blanks = 0;

            line = Quote().Replace(line, string.Empty);

            var heading = Heading().Match(line);
            if (heading.Success)
            {
                lines.Add(new NoteLine(NoteLineKind.Heading, Inline(heading.Groups["text"].Value),
                    Level: heading.Groups["hashes"].Length));
                continue;
            }

            var bullet = Bullet().Match(line);
            if (bullet.Success)
            {
                lines.Add(new NoteLine(NoteLineKind.Bullet, Inline(line[bullet.Length..]),
                    Indent: bullet.Groups["indent"].Length));
                continue;
            }

            lines.Add(new NoteLine(NoteLineKind.Paragraph, Inline(line)));
        }

        while (lines.Count > 0 && lines[^1].Kind == NoteLineKind.Blank) lines.RemoveAt(lines.Count - 1);
        return lines.Count == 0 ? fallback : lines;
    }

    /// <summary>The same document as plain text: bullets as •, a link as "label (address)".</summary>
    internal static string ToPlainText(string? markdown)
    {
        var sb = new StringBuilder();
        foreach (var line in Parse(markdown))
        {
            if (sb.Length > 0) sb.Append('\n');
            if (line.Kind == NoteLineKind.Bullet) sb.Append(' ', line.Indent).Append("• ");
            foreach (var run in line.Runs)
                sb.Append(run.Url is null || run.Url == run.Text ? run.Text : $"{run.Text} ({run.Url})");
        }
        return sb.ToString();
    }

    static List<NoteRun> Inline(string line)
    {
        var runs = new List<NoteRun>();
        var index = 0;
        foreach (Match m in InlineToken().Matches(line))
        {
            AddText(runs, line[index..m.Index]);
            index = m.Index + m.Length;
            if (m.Groups["alt"].Success) AddText(runs, m.Groups["alt"].Value); // an image: only its description survives
            else if (m.Groups["label"].Success)
                runs.Add(new NoteRun(WebUtility.HtmlDecode(m.Groups["label"].Value), Url: m.Groups["url"].Value));
            else if (m.Groups["auto"].Success)
                runs.Add(new NoteRun(m.Groups["auto"].Value, Url: m.Groups["auto"].Value));
            else if (m.Groups["code"].Success) AddText(runs, m.Groups["code"].Value);
            else if (m.Groups["bold"].Success) runs.Add(new NoteRun(WebUtility.HtmlDecode(m.Groups["bold"].Value), Bold: true));
        }
        AddText(runs, line[index..]);
        return runs;
    }

    static void AddText(List<NoteRun> runs, string text)
    {
        text = WebUtility.HtmlDecode(Italic().Replace(text, "${text}"));
        if (text.Length > 0) runs.Add(new NoteRun(text));
    }

    [GeneratedRegex(@"<!--.*?-->", RegexOptions.Singleline)]
    private static partial Regex HtmlComment();

    [GeneratedRegex(@"<br\s*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex LineBreak();

    [GeneratedRegex(@"</?(?!(?:https?|mailto):)[a-zA-Z][^>\n]*>")]
    private static partial Regex HtmlTag();

    [GeneratedRegex(@"^[ \t]{0,3}(?:(?:-[ \t]*){3,}|(?:\*[ \t]*){3,}|(?:_[ \t]*){3,})$")]
    private static partial Regex Rule();

    [GeneratedRegex(@"^[ \t]{0,3}(?:```|~~~)")]
    private static partial Regex Fence();

    [GeneratedRegex(@"^[ \t]*\|?[ \t]*:?-{2,}:?[ \t]*(?:\|[ \t]*:?-{2,}:?[ \t]*)*\|?[ \t]*$")]
    private static partial Regex TableSeparator();

    [GeneratedRegex(@"^(?:[ \t]{0,3}>[ \t]?)+")]
    private static partial Regex Quote();

    [GeneratedRegex(@"^[ \t]{0,3}(?<hashes>#{1,6})[ \t]+(?<text>.+?)(?:[ \t]+#+)?[ \t]*$")]
    private static partial Regex Heading();

    [GeneratedRegex(@"^(?<indent>[ \t]*)[-*+][ \t]+")]
    private static partial Regex Bullet();

    [GeneratedRegex(
        @"!\[(?<alt>[^\]]*)\]\([^)]*\)"
        + @"|\[(?<label>[^\]]+)\]\((?<url>[^)\s]+)(?:\s+""[^""]*"")?\)"
        + @"|<(?<auto>(?:https?|mailto):[^>\s]+)>"
        + @"|`(?<code>[^`\n]+)`"
        + @"|\*\*(?<bold>.+?)\*\*|__(?<bold>.+?)__",
        RegexOptions.IgnoreCase)]
    private static partial Regex InlineToken();

    [GeneratedRegex(@"(?<![\w*])\*(?!\s)(?<text>[^*\n]+?)(?<!\s)\*(?![\w*])")]
    private static partial Regex Italic();
}
