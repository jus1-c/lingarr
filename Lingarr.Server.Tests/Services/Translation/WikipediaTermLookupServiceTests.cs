using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Lingarr.Server.Services.Translation;
using Moq;
using Moq.Protected;
using Xunit;

namespace Lingarr.Server.Tests.Services.Translation;

public class WikipediaTermLookupServiceTests
{
    [Fact]
    public async Task LookupAsync_ReturnsOrderedWikipediaExtracts()
    {
        var handler = new Mock<HttpMessageHandler>();
        Uri? requestedUri = null;
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((request, _) => requestedUri = request.RequestUri)
            .ReturnsAsync(new HttpResponseMessage
            {
                StatusCode = HttpStatusCode.OK,
                Content = new StringContent(
                    """{"query":{"pages":{"101":{"title":"Yuki Nagato","index":2,"extract":"Yuki is an alien."},"100":{"title":"Haruhi Suzumiya","index":1,"extract":"Haruhi is a student."}}}}""",
                    Encoding.UTF8,
                    "application/json")
            });
        var service = new WikipediaTermLookupService(new HttpClient(handler.Object));

        var result = await service.LookupAsync("Haruhi Suzumiya Yuki", CancellationToken.None);

        Assert.NotNull(result);
        Assert.True(result!.IndexOf("Haruhi Suzumiya", StringComparison.Ordinal) <
                    result.IndexOf("Yuki Nagato", StringComparison.Ordinal));
        Assert.Contains("Yuki is an alien.", result);
        Assert.NotNull(requestedUri);
        Assert.Contains("action=query", requestedUri!.Query);
        Assert.Contains("gsrsearch=Haruhi", Uri.UnescapeDataString(requestedUri.Query));
    }

    [Fact]
    public async Task LookupAsync_RateLimited_RetriesOnceAfterRetryAfter()
    {
        var handler = new Mock<HttpMessageHandler>();
        var calls = 0;
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(() =>
            {
                calls++;
                if (calls == 1)
                {
                    var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                    limited.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(
                        TimeSpan.Zero);
                    return limited;
                }

                return new HttpResponseMessage
                {
                    StatusCode = HttpStatusCode.OK,
                    Content = new StringContent(
                        """{"query":{"pages":{"1":{"title":"Haruhi","index":1,"extract":"Student."}}}}""",
                        Encoding.UTF8,
                        "application/json")
                };
            });
        var service = new WikipediaTermLookupService(new HttpClient(handler.Object));

        var result = await service.LookupAsync("Haruhi", CancellationToken.None);

        Assert.Equal(2, calls);
        Assert.Contains("Student.", result);
    }

    [Fact]
    public async Task LookupAsync_WhenNoPages_ReturnsNull()
    {        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage
            {
                StatusCode = HttpStatusCode.OK,
                Content = new StringContent("""{"query":{"pages":{}}}""", Encoding.UTF8, "application/json")
            });
        var service = new WikipediaTermLookupService(new HttpClient(handler.Object));

        var result = await service.LookupAsync("Unknown term", CancellationToken.None);

        Assert.Null(result);
    }
}
