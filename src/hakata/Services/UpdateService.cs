using System;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Hakata.Services;

/// <summary>A published release newer than the running build.</summary>
internal sealed record UpdateResponse(string Tag, string Url, string ReleaseNotes);

internal interface IUpdateService
{
    /// <summary>The newer release, or null when this build is current or no feed is configured.</summary>
    Task<UpdateResponse?> CheckForUpdates();
}

/// <summary>
/// Checks for updates: installed builds query the Velopack feed as the single source of truth
/// (and fetch release notes for that version from GitHub); portable and dev builds read the GitHub
/// "latest release" endpoint directly.
/// </summary>
internal sealed class UpdateService : IUpdateService
{
    readonly AppMetadata metadata;
    readonly HttpClient http;
    readonly IUpdateInstaller installer;

    public UpdateService(AppMetadata metadata, HttpClient http, IUpdateInstaller? installer = null)
    {
        this.metadata = metadata;
        this.http = http;
        this.installer = installer ?? new VelopackInstaller(metadata);
    }

    public async Task<UpdateResponse?> CheckForUpdates()
    {
        // the feed is tiny: bound the wait and cap the body, a hung or huge feed must not hang the check
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        if (installer.IsAvailable)
        {
            var version = await installer.CheckAsync(cts.Token).ConfigureAwait(false);
            if (version is null) return null;

            var (tag, url, notes) = await FetchReleaseMetadataAsync(version, cts.Token).ConfigureAwait(false);
            return new UpdateResponse(tag, url, notes);
        }

        if (metadata.APILink.Length == 0) return null;

        var json = await SendGitHubGetAsync(metadata.APILink, throwOnErrorStatus: true, cts.Token).ConfigureAwait(false);
        if (json is null) return null;

        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException) { return null; } // a non-JSON feed claims no update instead of failing the check
        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            // a non-release JSON (no tag_name) claims no update instead of throwing KeyNotFoundException
            if (!doc.RootElement.TryGetProperty("tag_name", out var tagEl) || tagEl.ValueKind != JsonValueKind.String)
                return null;
            var tag = tagEl.GetString()?.Trim() ?? "";
            var version = TagVersion(tag);
            // an unreadable tag claims no update instead of failing the whole check
            if (version is null || metadata.Version >= version) return null;

            return new UpdateResponse(
                tag.TrimStart('v', 'V'),
                ReadString(doc.RootElement, "html_url"),
                ReadString(doc.RootElement, "body"));
        }
    }

    async Task<(string Tag, string Url, string Notes)> FetchReleaseMetadataAsync(string version, CancellationToken ct)
    {
        var fallbackTag = version.TrimStart('v', 'V');
        var fallbackUrl = metadata.ReleaseByTagLink($"v{fallbackTag}");
        if (metadata.APILink.Length == 0) return (fallbackTag, fallbackUrl, "");

        foreach (var candidate in new[] { $"v{fallbackTag}", fallbackTag })
        {
            try
            {
                var json = await SendGitHubGetAsync(metadata.ReleaseApiLink(candidate), throwOnErrorStatus: false, ct)
                    .ConfigureAwait(false);
                if (json is null) continue;

                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;

                var tag = ReadString(doc.RootElement, "tag_name").Trim().TrimStart('v', 'V');
                var url = ReadString(doc.RootElement, "html_url");
                var notes = ReadString(doc.RootElement, "body");
                return (
                    tag.Length > 0 ? tag : fallbackTag,
                    url.Length > 0 ? url : metadata.ReleaseByTagLink(candidate),
                    notes);
            }
            catch (Exception)
            {
                // notes and URL are presentation only: an already-succeeded Velopack check is never aborted
                break;
            }
        }

        return (fallbackTag, fallbackUrl, "");
    }

    async Task<string?> SendGitHubGetAsync(string url, bool throwOnErrorStatus, CancellationToken ct)
    {
        // the client is the app-wide one shared with provider traffic, so the User-Agent travels on
        // this request instead of becoming a default header every other call would inherit
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd(metadata.Title);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            if (throwOnErrorStatus)
            {
                throw new HttpRequestException(
                    $"The update server returned an unexpected response ({response.StatusCode}).",
                    null,
                    response.StatusCode);
            }
            return null;
        }
        return await ProviderHttp.ReadTextCappedAsync(response.Content, 256_000, ct).ConfigureAwait(false);
    }

    static string ReadString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";

    /// <summary>"v1.2.3" or "1.2.3-rc1": only the leading numbers compare, a suffix never throws.</summary>
    static Version? TagVersion(string tag)
    {
        var text = tag.TrimStart('v', 'V');
        var end = 0;
        while (end < text.Length && (char.IsDigit(text[end]) || text[end] == '.')) end++;
        return Version.TryParse(text[..end].TrimEnd('.'), out var version) ? version : null;
    }
}
