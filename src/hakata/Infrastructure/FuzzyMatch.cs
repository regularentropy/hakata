using System;
using System.Buffers;
using Avalonia.Controls;

namespace Hakata.Infrastructure;

/// <summary>
/// Loose matching for the pickers: ignores case and separators, and tolerates gaps, so
/// "deepseek 4.1 flash" still finds "deepseek-v4.1-flash", and the abbreviation "dsv4flash" finds it too.
/// </summary>
public static class FuzzyMatch
{
    const int StackLimit = 256;

    [ThreadStatic] internal static bool ShowAll;

    /// <summary>The predicate as a value, so XAML can assign it: <c>ItemFilter="{x:Static infra:FuzzyMatch.Predicate}"</c>.</summary>
    public static readonly AutoCompleteFilterPredicate<object?> Predicate =
        (search, item) => ShowAll || Matches(search, item);

    /// <summary>Predicate for <c>AutoCompleteBox.ItemFilter</c>; an empty search lists everything.</summary>
    public static bool Matches(string? search, object? item)
    {
        if (string.IsNullOrEmpty(search)) return true;

        char[]? queryPool = null;
        Span<char> queryBuf = search.Length <= StackLimit
            ? stackalloc char[StackLimit]
            : (queryPool = ArrayPool<char>.Shared.Rent(search.Length));
        char[]? namePool = null;
        try
        {
            var queryLen = Normalize(search, queryBuf);
            if (queryLen == 0) return true;
            var query = queryBuf[..queryLen];

            var rawName = item?.ToString();
            if (string.IsNullOrEmpty(rawName)) return false;

            Span<char> nameBuf = rawName.Length <= StackLimit
                ? stackalloc char[StackLimit]
                : (namePool = ArrayPool<char>.Shared.Rent(rawName.Length));
            var nameLen = Normalize(rawName, nameBuf);
            if (nameLen == 0) return false;
            var name = nameBuf[..nameLen];

            if (name.Contains(query, StringComparison.Ordinal)) return true;

            // Substring missed: accept the query as an in-order subsequence of the name.
            var matched = 0;
            foreach (var c in name)
                if (matched < query.Length && c == query[matched]) matched++;
            return matched == query.Length;
        }
        finally
        {
            if (queryPool is not null) ArrayPool<char>.Shared.Return(queryPool);
            if (namePool is not null) ArrayPool<char>.Shared.Return(namePool);
        }
    }

    /// <summary>Lower-cases and drops everything that is not a letter or digit into <paramref name="dest"/>.</summary>
    static int Normalize(ReadOnlySpan<char> value, Span<char> dest)
    {
        var length = 0;
        foreach (var c in value)
            if (char.IsLetterOrDigit(c)) dest[length++] = char.ToLowerInvariant(c);
        return length;
    }
}
