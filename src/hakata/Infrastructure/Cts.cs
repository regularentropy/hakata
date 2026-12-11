using System;
using System.Threading;

namespace Hakata.Infrastructure;

/// <summary>Helpers for replacing, cancelling, and disposing <see cref="CancellationTokenSource"/> slots.</summary>
public static class Cts
{
    public static void SafeCancel(CancellationTokenSource? source)
    {
        if (source is null) return;
        try { source.Cancel(); } catch (ObjectDisposedException) { }
    }

    public static void SafeCancel(params ReadOnlySpan<CancellationTokenSource?> sources)
    {
        foreach (var source in sources) SafeCancel(source);
    }

    public static CancellationTokenSource Replace(ref CancellationTokenSource? slot, bool cancelPrevious = false)
    {
        var next = new CancellationTokenSource();
        var prev = Interlocked.Exchange(ref slot, next);
        if (cancelPrevious) SafeCancel(prev);
        prev?.Dispose();
        return next;
    }

    public static void CancelAndDispose(ref CancellationTokenSource? slot)
    {
        var prev = Interlocked.Exchange(ref slot, null);
        SafeCancel(prev);
        prev?.Dispose();
    }
}
