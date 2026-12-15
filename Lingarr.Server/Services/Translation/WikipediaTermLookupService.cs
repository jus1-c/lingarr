using System.Net;
using System.Text.Json;
using Lingarr.Server.Interfaces.Services;

namespace Lingarr.Server.Services.Translation;

public class WikipediaTermLookupService : ITermLookupService
{
    private const int MaxExtractLength = 800;
    private static readonly TimeSpan DefaultRetryAfter = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MaxRetryAfter = TimeSpan.FromSeconds(60);
    private readonly HttpClient _httpClient;
    private readonly ITermLookupThrottle? _throttle;

    public WikipediaTermLookupService(HttpClient httpClient, ITermLookupThrottle? throttle = null)
    {
        _httpClient = httpClient;
        _throttle = throttle;
    }

    /// <inheritdoc />
    public async Task<string?> LookupAsync(string query, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return null;
        }

        var url = "https://en.wikipedia.org/w/api.php?action=query"
            + "&generator=search&gsrsearch=" + Uri.EscapeDataString(query)
            + "&gsrlimit=2&prop=extracts&exintro=1&explaintext=1&format=json";

        using var response = await SendWithRetryAsync(url, cancellationToken);
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("query", out var queryElement)
            || !queryElement.TryGetProperty("pages", out var pages)
            || pages.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var results = new List<(int Index, string Text)>();
        foreach (var page in pages.EnumerateObject())
        {
            var value = page.Value;
            if (!value.TryGetProperty("extract", out var extractElement))
            {
                continue;
            }

            var extract = extractElement.GetString();
            if (string.IsNullOrWhiteSpace(extract))
            {
                continue;
            }

            var title = value.TryGetProperty("title", out var titleElement)
                ? titleElement.GetString()
                : null;
            var index = value.TryGetProperty("index", out var indexElement)
                && indexElement.TryGetInt32(out var parsedIndex)
                    ? parsedIndex
                    : int.MaxValue;

            var text = string.IsNullOrWhiteSpace(title)
                ? extract.Trim()
                : $"{title.Trim()}: {extract.Trim()}";
            if (text.Length > MaxExtractLength)
            {
                text = text[..MaxExtractLength];
            }

            results.Add((index, text));
        }

        if (results.Count == 0)
        {
            return null;
        }

        return string.Join("\n", results.OrderBy(result => result.Index).Select(result => result.Text));
    }

    private async Task<HttpResponseMessage> SendWithRetryAsync(
        string url,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            var response = await SendOnceAsync(url, cancellationToken);
            if (response.StatusCode != HttpStatusCode.TooManyRequests || attempt > 0)
            {
                return response;
            }

            var delay = GetRetryAfter(response);
            response.Dispose();
            if (_throttle != null)
            {
                await _throttle.DelayAsync(delay, cancellationToken);
            }
            else
            {
                await Task.Delay(delay, cancellationToken);
            }
        }
    }

    private Task<HttpResponseMessage> SendOnceAsync(string url, CancellationToken cancellationToken)
    {
        return _throttle == null
            ? SendAsync(url, cancellationToken)
            : _throttle.RunAsync(token => SendAsync(url, token), cancellationToken);
    }

    private async Task<HttpResponseMessage> SendAsync(string url, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("Lingarr/1.0 (https://github.com/lingarr-translate/lingarr)");
        return await _httpClient.SendAsync(request, cancellationToken);
    }

    private static TimeSpan GetRetryAfter(HttpResponseMessage response)
    {
        var retryAfter = response.Headers.RetryAfter;
        var delay = retryAfter?.Delta
            ?? (retryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : DefaultRetryAfter);
        return delay < TimeSpan.Zero ? TimeSpan.Zero
            : delay > MaxRetryAfter ? MaxRetryAfter
            : delay;
    }
}
