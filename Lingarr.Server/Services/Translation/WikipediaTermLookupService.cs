using System.Text.Json;
using Lingarr.Server.Interfaces.Services;

namespace Lingarr.Server.Services.Translation;

public class WikipediaTermLookupService : ITermLookupService
{
    private const int MaxExtractLength = 800;
    private readonly HttpClient _httpClient;

    public WikipediaTermLookupService(HttpClient httpClient)
    {
        _httpClient = httpClient;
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

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("Lingarr/1.0 (https://github.com/lingarr-translate/lingarr)");
        using var response = await _httpClient.SendAsync(request, cancellationToken);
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
}
