using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SPO2SQL.Logging;
using SPO2SQL.SqlServer;

namespace SPO2SQL.SharePoint.Graph;

/// <summary>
/// SPIKE (not wired into the sync pipeline): reads a SharePoint list through
/// Microsoft Graph (`/sites/{siteId}/lists/{listId}/items`, optionally the
/// `/delta` endpoint) and streams pages as <see cref="ISyncItem"/>s — the
/// same shape <c>SPOList.ReadPagesAsync</c> produces for CSOM. The configured
/// <see cref="HttpClient"/> must have BaseAddress
/// <c>https://graph.microsoft.com/v1.0/</c> and the token provider must
/// supply a Graph-scoped token (see <c>SPOUser.GetAccessTokenAsync(siteUrl, scope)</c>).
/// The caller owns the <see cref="HttpClient"/> (e.g. from IHttpClientFactory);
/// this reader never disposes it.
/// See docs/GRAPH-SPIKE.md.
/// </summary>
internal sealed class GraphListReader
{
    private readonly HttpClient _httpClient;
    private readonly Func<Task<string>> _accessTokenProvider;
    private readonly string _siteUrl;
    private readonly string _listTitle;
    private readonly int _pageSize;
    private readonly bool _useDelta;
    private readonly string? _initialDeltaLink;
    private readonly int _maxRetries;

    private string? _siteId;
    private string? _listId;

    public GraphListReader(
        HttpClient httpClient,
        Func<Task<string>> accessTokenProvider,
        string siteUrl,
        string listTitle,
        int pageSize = 500,
        bool useDelta = false,
        string? initialDeltaLink = null,
        int maxRetries = 3)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(accessTokenProvider);
        ArgumentException.ThrowIfNullOrWhiteSpace(siteUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(listTitle);
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRetries, 0);

        if (httpClient.BaseAddress == null)
        {
            throw new ArgumentException(
                "HttpClient.BaseAddress must be set (expected https://graph.microsoft.com/v1.0/).",
                nameof(httpClient));
        }

        _httpClient = httpClient;
        _accessTokenProvider = accessTokenProvider;
        _siteUrl = siteUrl;
        _listTitle = listTitle;
        _pageSize = pageSize;
        _useDelta = useDelta;
        _initialDeltaLink = initialDeltaLink;
        _maxRetries = maxRetries;
    }

    /// <summary>
    /// Delta link captured from the most recent delta enumeration. Persisting
    /// this per list (a future Metadata column) is what makes subsequent
    /// incremental Graph reads return only changes.
    /// </summary>
    public string? DeltaLink { get; private set; }

    public async Task ResolveAsync(CancellationToken cancellationToken = default)
    {
        if (_siteId != null && _listId != null)
        {
            return;
        }

        if (_siteId == null)
        {
            var siteUri = new Uri(_siteUrl);
            string path = string.Join(
                "/",
                siteUri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries)
                    .Select(Uri.EscapeDataString));

            string siteRequest = path.Length == 0
                ? $"sites/{siteUri.Host}"
                : $"sites/{siteUri.Host}:/{path}";

            using JsonDocument siteDocument = await GetJsonAsync(siteRequest, cancellationToken).ConfigureAwait(false);
            _siteId = siteDocument.RootElement.GetProperty("id").GetString()
                ?? throw new InvalidOperationException($"Graph site resolution returned no id for '{_siteUrl}'.");
        }

        string escapedTitle = _listTitle.Replace("'", "''", StringComparison.Ordinal);
        string filter = Uri.EscapeDataString($"displayName eq '{escapedTitle}'");
        string listRequest = $"sites/{_siteId}/lists?$select=id,displayName&$filter={filter}";

        using JsonDocument listDocument = await GetJsonAsync(listRequest, cancellationToken).ConfigureAwait(false);
        JsonElement lists = listDocument.RootElement.GetProperty("value");
        if (lists.ValueKind != JsonValueKind.Array || lists.GetArrayLength() == 0)
        {
            throw new InvalidOperationException(
                $"Graph list '{_listTitle}' was not found on site '{_siteUrl}'.");
        }

        _listId = lists[0].GetProperty("id").GetString()
            ?? throw new InvalidOperationException($"Graph list '{_listTitle}' returned no id.");
    }

    public async IAsyncEnumerable<IReadOnlyList<ISyncItem>> ReadPagesAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await ResolveAsync(cancellationToken).ConfigureAwait(false);

        string? nextUrl = _initialDeltaLink ?? BuildFirstPageUrl();
        bool deltaResynced = false;

        while (nextUrl != null)
        {
            cancellationToken.ThrowIfCancellationRequested();

            JsonDocument document;
            try
            {
                document = await GetJsonAsync(nextUrl, cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (
                ex.StatusCode == HttpStatusCode.Gone && _useDelta && !deltaResynced)
            {
                // Expired delta token: restart from a fresh delta enumeration
                // (full resync) exactly once per read.
                deltaResynced = true;
                nextUrl = BuildFirstPageUrl();
                continue;
            }

            using JsonDocument documentOwner = document;
            JsonElement root = document.RootElement;

            if (root.TryGetProperty("@microsoft.graph.deltaLink", out JsonElement deltaLink) &&
                deltaLink.ValueKind == JsonValueKind.String)
            {
                DeltaLink = deltaLink.GetString();
            }

            var items = new List<ISyncItem>();
            if (root.TryGetProperty("value", out JsonElement values) && values.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in values.EnumerateArray())
                {
                    // Delta tombstones carry id + a "deleted" facet and no
                    // fields object. The spike skips them; production must
                    // translate them into soft-deletes (see GRAPH-SPIKE.md).
                    if (!GraphFieldConverter.TryGetProperty(item, "fields", out _) &&
                        GraphFieldConverter.TryGetProperty(item, "deleted", out _))
                    {
                        continue;
                    }

                    items.Add(GraphSyncItem.FromJson(item));
                }
            }

            nextUrl = root.TryGetProperty("@odata.nextLink", out JsonElement nextLink) &&
                      nextLink.ValueKind == JsonValueKind.String
                ? nextLink.GetString()
                : null;

            yield return items;
        }
    }

    private string BuildFirstPageUrl()
    {
        string items = $"sites/{_siteId}/lists/{_listId}/items";
        return _useDelta
            ? $"{items}/delta?$expand=fields&$select=id,fields&$top={_pageSize}"
            : $"{items}?$expand=fields&$select=id,fields&$top={_pageSize}";
    }

    private async Task<JsonDocument> GetJsonAsync(string url, CancellationToken cancellationToken)
    {
        for (int attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            string token = await _accessTokenProvider().ConfigureAwait(false);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            using HttpResponseMessage response =
                await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);

            if (response.IsSuccessStatusCode)
            {
                string json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                return JsonDocument.Parse(json);
            }

            HttpStatusCode status = response.StatusCode;
            bool transient = status is HttpStatusCode.TooManyRequests
                or HttpStatusCode.ServiceUnavailable
                or HttpStatusCode.RequestTimeout
                or HttpStatusCode.GatewayTimeout;

            if (!transient || attempt >= _maxRetries)
            {
                throw new HttpRequestException(
                    $"Graph request failed: {(int)status} {status} for '{url}'.",
                    null,
                    status);
            }

            TimeSpan delay = RetryPolicy.ParseRetryAfter(
                    response.Headers.RetryAfter?.ToString(), DateTimeOffset.UtcNow)
                ?? TimeSpan.FromSeconds(Math.Pow(2, attempt));
            if (delay > TimeSpan.FromMinutes(5))
            {
                delay = TimeSpan.FromMinutes(5);
            }

            Logger.LogWarning(
                $"Graph request throttled ({(int)status}); retrying in {delay.TotalSeconds:0}s (attempt {attempt + 1}/{_maxRetries}).");
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }
    }
}
