using System.Net;
using System.Net.Sockets;
using System.Text;
using Xunit;
using ZiziBot.Application.Infrastructure.WebParser;

namespace ZiziBot.Tests.Features;

public class RssParserUtilTests
{
    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public void IsTransientRssError_ReturnsTrue_ForRetryableHttpStatus(HttpStatusCode statusCode)
    {
        var exception = new HttpRequestException("status", null, statusCode);

        exception.IsTransientRssError().ShouldBeTrue();
    }

    [Fact]
    public void IsTransientRssError_ReturnsTrue_ForNetworkFailure()
    {
        var exception = new HttpRequestException("connection refused");

        exception.IsTransientRssError().ShouldBeTrue();
    }

    [Fact]
    public void IsTransientRssError_ReturnsTrue_ForTimeout()
    {
        new TimeoutException().IsTransientRssError().ShouldBeTrue();
        new TaskCanceledException("timeout").IsTransientRssError().ShouldBeTrue();
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.Gone)]
    public void IsTransientRssError_ReturnsFalse_ForPermanentHttpStatus(HttpStatusCode statusCode)
    {
        var exception = new HttpRequestException("status", null, statusCode);

        exception.IsTransientRssError().ShouldBeFalse();
    }

    [Fact]
    public void IsTransientRssError_ReturnsFalse_ForParseError()
    {
        new FormatException("not a feed").IsTransientRssError().ShouldBeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void IsTransientRssError_FollowsDetectionException(bool isTransient)
    {
        var exception = new RssDetectionException("Unable to detect rss Url: https://example.com", null, isTransient);

        exception.IsTransientRssError().ShouldBe(isTransient);
    }

    [Theory]
    [InlineData("https://github.com/dbeaver/dbeaver/releases", "https://github.com/dbeaver/dbeaver/releases.atom", true)]
    [InlineData("https://github.com/DBeaver/dbeaver/releases/", "http://github.com/dbeaver/dbeaver/releases", true)]
    [InlineData("https://Example.com/blog/feed/", "https://example.com/blog/feed", true)]
    [InlineData("https://example.com/blog/Feed", "https://example.com/blog/feed", false)]
    [InlineData("https://example.com/?feed=rss", "https://example.com/?feed=atom", false)]
    [InlineData("https://github.com/dbeaver/dbeaver/releases", "https://github.com/dbeaver/dbeaver/commits", false)]
    public void ToSubscriptionKey_ComparesFeedUrls(string first, string second, bool isSame)
    {
        (first.ToSubscriptionKey() == second.ToSubscriptionKey()).ShouldBe(isSame);
    }

    [Fact]
    public async Task DetectRss_Http503_IsTransient_AndRetries()
    {
        using var server = StartStatusServer(503, "Service Unavailable");

        var exception = await Should.ThrowAsync<RssDetectionException>(() => server.Url.DetectRss(throwIfError: true));

        exception.IsTransient.ShouldBeTrue();
        exception.InnerException.ShouldBeOfType<HttpRequestException>();
        server.RequestCount.ShouldBeGreaterThan(3);
    }

    [Fact]
    public async Task DetectRss_Http404_IsPermanent_AndDoesNotRetry()
    {
        using var server = StartStatusServer(404, "Not Found");

        var exception = await Should.ThrowAsync<RssDetectionException>(() => server.Url.DetectRss(throwIfError: true));

        exception.IsTransient.ShouldBeFalse();
        server.RequestCount.ShouldBeLessThanOrEqualTo(2);
    }

    private sealed class StatusServer(TcpListener listener, string url, int statusCode, string reason) : IDisposable
    {
        private int _requestCount;
        private readonly CancellationTokenSource _cts = new();

        public string Url { get; } = url;
        public int RequestCount => _requestCount;

        public void Start()
        {
            _ = Task.Run(async () =>
            {
                while (!_cts.IsCancellationRequested)
                {
                    try
                    {
                        using var client = await listener.AcceptTcpClientAsync(_cts.Token);
                        Interlocked.Increment(ref _requestCount);

                        using var stream = client.GetStream();
                        var buffer = new byte[4096];
                        _ = await stream.ReadAsync(buffer, _cts.Token);

                        var response = $"HTTP/1.1 {statusCode} {reason}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(response), _cts.Token);
                    }
                    catch
                    {
                        // listener stopped or client dropped; the test asserts on the detection result
                    }
                }
            });
        }

        public void Dispose()
        {
            _cts.Cancel();
            listener.Stop();
            _cts.Dispose();
        }
    }

    private static StatusServer StartStatusServer(int statusCode, string reason)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var server = new StatusServer(listener, $"http://127.0.0.1:{port}/feed", statusCode, reason);
        server.Start();

        return server;
    }
}
