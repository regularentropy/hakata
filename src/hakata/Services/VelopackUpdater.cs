using System;
using System.Threading.Tasks;
using Velopack;
using Velopack.Sources;

namespace Hakata.Services;

/// <summary>
/// Installs a release through Velopack. Only a build installed by a Velopack Setup/package can
/// self-update; a portable or dev build reports <see cref="IsInstalled"/> false and keeps the
/// "open the release page" path.
/// </summary>
internal static class VelopackUpdater
{
    static UpdateManager? manager;

    /// <summary>True when the running copy lives in a Velopack install.</summary>
    internal static bool IsInstalled
    {
        get
        {
            try { return new UpdateManager(new GithubSource("https://github.com/regularentropy/hakata", null, false)).IsInstalled; }
            catch (Exception) { return false; }
        }
    }

    static bool IsElevated() =>
        OperatingSystem.IsWindows()
        && new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent())
            .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);

    /// <summary>Downloads the newest release from the GitHub feed and restarts into it.
    /// Returns false when nothing newer is installable; throws on a network or package failure.</summary>
    internal static async Task<bool> DownloadAndRestartAsync(AppMetadata metadata)
    {
        manager ??= new UpdateManager(new GithubSource($"https://github.com/regularentropy/{metadata.RepositoryName}", null, false));
        if (!manager.IsInstalled) return false;
        // an elevated process must not replace a per-user install: the update waits for a normal launch
        if (IsElevated()) throw new InvalidOperationException("Run Hakata without administrator rights to install the update.");
        var info = await manager.CheckForUpdatesAsync().ConfigureAwait(false);
        if (info is null) return false;
        await manager.DownloadUpdatesAsync(info).ConfigureAwait(false);
        manager.ApplyUpdatesAndRestart(info);
        return true;
    }
}
