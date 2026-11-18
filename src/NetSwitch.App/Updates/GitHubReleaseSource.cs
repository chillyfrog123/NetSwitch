using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace NetSwitch.App.Updates;

public enum UpdateStatus { Available, UpToDate, NoStableRelease, PrivateOrUnavailable, RateLimited, NetworkError, InvalidResponse, Disabled, Throttled, Cancelled, Busy }
public sealed record StableRelease(StableVersion Version, string Tag, Uri Page);
public sealed record ReleaseResult(UpdateStatus Status, StableRelease? Release = null);
public interface IReleaseSource { Task<ReleaseResult> FetchAsync(CancellationToken cancellationToken = default); }

public sealed class GitHubReleaseSource : IReleaseSource, IDisposable
{
    public const int MaximumResponseBytes = 64 * 1024;
    public static Uri LatestPage { get; } = new("https://github.com/chillyfrog123/NetSwitch/releases/latest");
    private const string RepositoryPage = "https://github.com/chillyfrog123/NetSwitch/releases/tag/";
    private readonly HttpClient _http;
    private readonly bool _ownsClient;

    public GitHubReleaseSource() : this(new HttpClient(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
    }) { Timeout = TimeSpan.FromSeconds(10) }, true) { }

    public GitHubReleaseSource(HttpClient http) : this(http, false) { }
    private GitHubReleaseSource(HttpClient http, bool ownsClient) { _http = http; _ownsClient = ownsClient; }

    public async Task<ReleaseResult> FetchAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/repos/chillyfrog123/NetSwitch/releases/latest");
            request.Headers.UserAgent.Add(new ProductInfoHeaderValue("NetSwitch", "1.0"));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Unauthorized) return new(UpdateStatus.PrivateOrUnavailable);
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests) return new(UpdateStatus.RateLimited);
            if (!response.IsSuccessStatusCode) return new(UpdateStatus.NetworkError);
            if (response.Content.Headers.ContentLength > MaximumResponseBytes) return new(UpdateStatus.InvalidResponse);
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            using var bounded = new MemoryStream();
            byte[] buffer = new byte[4096];
            while (true)
            {
                int read = await stream.ReadAsync(buffer, deadline.Token).ConfigureAwait(false);
                if (read == 0) break;
                if (bounded.Length + read > MaximumResponseBytes) return new(UpdateStatus.InvalidResponse);
                bounded.Write(buffer, 0, read);
            }
            using var document = JsonDocument.Parse(bounded.ToArray(), new JsonDocumentOptions { MaxDepth = 16 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("draft", out var draft) ||
                !root.TryGetProperty("prerelease", out var prerelease) || draft.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                prerelease.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return new(UpdateStatus.InvalidResponse);
            if (draft.GetBoolean() || prerelease.GetBoolean()) return new(UpdateStatus.NoStableRelease);
            if (!root.TryGetProperty("tag_name", out var tagProperty) || tagProperty.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("html_url", out var urlProperty) || urlProperty.ValueKind != JsonValueKind.String) return new(UpdateStatus.InvalidResponse);
            string? tag = tagProperty.GetString();
            if (!StableVersion.TryParse(tag, out var version)) return new(UpdateStatus.InvalidResponse);
            var page = new Uri(RepositoryPage + Uri.EscapeDataString(tag!));
            if (!Uri.TryCreate(urlProperty.GetString(), UriKind.Absolute, out var supplied) || !IsTrustedReleasePage(supplied) ||
                !string.Equals(supplied.AbsoluteUri, page.AbsoluteUri, StringComparison.Ordinal)) return new(UpdateStatus.InvalidResponse);
            return new(UpdateStatus.Available, new(version, tag!, page));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return new(UpdateStatus.NetworkError); }
        catch (Exception error) when (error is HttpRequestException or IOException) { return new(UpdateStatus.NetworkError); }
        catch (Exception error) when (error is JsonException or ArgumentException or InvalidOperationException) { return new(UpdateStatus.InvalidResponse); }
    }

    public static bool IsTrustedReleasePage(Uri page)
    {
        if (!page.IsAbsoluteUri || page.Scheme != "https" || page.Host != "github.com" || !page.IsDefaultPort ||
            page.UserInfo.Length > 0 || page.Query.Length > 0 || page.Fragment.Length > 0) return false;
        if (page.AbsoluteUri == LatestPage.AbsoluteUri) return true;
        if (!page.AbsoluteUri.StartsWith(RepositoryPage, StringComparison.Ordinal)) return false;
        string tag = Uri.UnescapeDataString(page.AbsoluteUri[RepositoryPage.Length..]);
        return StableVersion.TryParse(tag, out _);
    }
    public void Dispose() { if (_ownsClient) _http.Dispose(); }
}
