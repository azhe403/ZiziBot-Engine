using CodeHollow.FeedReader;
using Flurl;
using Octokit;
using Serilog;
using ZiziBot.Application.Common.Constants;
using ZiziBot.Application.Common.Utils;
using System.Net;
using Feed = CodeHollow.FeedReader.Feed;

namespace ZiziBot.Application.Infrastructure.WebParser;

public class RssDetectionException(string message, Exception? innerException, bool isTransient)
    : Exception(message, innerException)
{
    /// <summary>True when the last detection attempt failed for a reason that may clear up on its own (network, timeout, 429, 5xx).</summary>
    public bool IsTransient { get; } = isTransient;
}

public static class RssParserUtil
{
    private static readonly ILogger Logger = LoggerUtil.CreateLogger(typeof(RssParserUtil));

    public static async Task<Feed> ReadRssAsync(this string rssUrl, bool throwIfError = false)
    {
        try
        {
            var feed = await FeedReader.ReadAsync(rssUrl, userAgent: Env.COMMON_UA);
            return feed;
        }
        catch (Exception e)
        {
            if (throwIfError)
                throw;

            Logger.Error(e, "Error reading rss: {RssUrl}. Message: {Message}", rssUrl, e.Message);

            return new Feed();
        }
    }

    private const int DetectRssMaxAttempt = 3;
    private static readonly HttpClient RssCandidateHttp = new(new HttpClientHandler
    {
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
    })
    {
        Timeout = TimeSpan.FromSeconds(30)
    };
    private static readonly TimeSpan DetectRssRetryDelay = TimeSpan.FromSeconds(2);

    public static async Task<string> DetectRss(this string rssUrl, int attempt = 1, bool throwIfError = false)
    {
        try
        {
            var fixedUrl = rssUrl.TrimEnd("/");

            // Each candidate is fetched from its URL, and a match returns the URL it was built from.
            // The first candidate is fetched as given but returned trimmed, as before.
            var candidates = new List<(string Fetch, string Result)> { (rssUrl, fixedUrl) };

            if ((rssUrl.IsGithubReleaseUrl() || rssUrl.IsGithubCommitsUrl()) && !fixedUrl.EndsWith(".atom"))
                candidates.Add(($"{fixedUrl}.atom", $"{fixedUrl}.atom"));  // AppendPathSegment(".atom") yields "releases/.atom", which GitHub answers with 404

            if (!rssUrl.EndsWith("/feed"))
                candidates.Add((rssUrl.AppendPathSegment("feed"), rssUrl.AppendPathSegment("feed")));

            if (!rssUrl.EndsWith("/rss"))
                candidates.Add((rssUrl.AppendPathSegment("rss"), rssUrl.AppendPathSegment("rss")));

            Exception? lastError = null;
            var lastAttemptTransient = false;

            for (var current = attempt; current <= DetectRssMaxAttempt; current++)
            {
                if (current > attempt)
                    await Task.Delay(DetectRssRetryDelay * (current - 1));

                var retryable = false;
                lastAttemptTransient = false;

                foreach (var (fetchUrl, resultUrl) in candidates)
                {
                    try
                    {
                        var read = await ReadRssCandidateAsync(fetchUrl);
                        if (!read.Items.IsEmpty())
                            return resultUrl;

                        retryable = true;
                    }
                    catch (Exception e)
                    {
                        lastError = e;
                        var transient = e.IsTransientRssError();
                        lastAttemptTransient |= transient;
                        retryable |= transient;

                        if (transient)
                            Logger.Warning(e, "Transient error reading RSS candidate: {Candidate}. Message: {Message}", fetchUrl, e.Message);
                        else
                            Logger.Debug(e, "Could not read RSS candidate: {Candidate}. Message: {Message}", fetchUrl, e.Message);
                    }
                }

                if (!retryable)
                    break;
            }

            throw new RssDetectionException($"Unable to detect rss Url: {rssUrl}", lastError, lastAttemptTransient);
        }
        catch (Exception e)
        {
            Logger.Warning(e, "Unable detect RSS from: {RssUrl}. Message: {Message}", rssUrl, e.Message);

            if (throwIfError)
                throw;

            return rssUrl;
        }
    }

    /// <summary>
    /// Fetches a candidate feed URL. Unlike FeedReader.ReadAsync, a non-success HTTP status is surfaced as
    /// HttpRequestException (with its status code) instead of being parsed as XML and failing with XmlException.
    /// </summary>
    private static async Task<Feed> ReadRssCandidateAsync(string url)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd(Env.COMMON_UA);

        using var response = await RssCandidateHttp.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Response status code {(int)response.StatusCode} for {url}", null, response.StatusCode);

        return FeedReader.ReadFromString(body);
    }

    /// <summary>
    /// True when the URL answers successfully, but what it answers cannot be parsed as a feed.
    /// False for a readable feed, and for a timeout, network or HTTP status failure.
    /// </summary>
    public static async Task<bool> IsUnparsableFeedAsync(this string url)
    {
        try
        {
            await ReadRssCandidateAsync(url);
            return false;
        }
        catch (Exception e)
        {
            return e is not HttpRequestException && !e.IsTransientRssError();
        }
    }

    /// <summary>
    /// Form of a feed URL to tell whether two of them are the same subscription. It is not meant to be fetched.
    /// Scheme, host case and trailing slash are ignored, and a GitHub releases or commits page equals its .atom feed.
    /// </summary>
    public static string ToSubscriptionKey(this string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
            return url.Trim().TrimEnd('/');

        var host = uri.IsDefaultPort ? uri.Host.ToLowerInvariant() : $"{uri.Host.ToLowerInvariant()}:{uri.Port}";
        var path = uri.AbsolutePath.TrimEnd('/');

        if (host is "github.com" or "www.github.com")
        {
            host = "github.com";
            // Owner and repository names are not case-sensitive
            path = path.ToLowerInvariant();

            if ((path.Contains("/releases") || path.Contains("/commits")) && path.EndsWith(".atom"))
                path = path[..^".atom".Length];
        }

        return host + path + uri.Query;
    }

    public static bool IsTransientRssError(this Exception e)
    {
        return e switch
        {
            RssDetectionException detection => detection.IsTransient,
            HttpRequestException http => http.StatusCode is null
                                         || http.StatusCode == HttpStatusCode.TooManyRequests
                                         || (int)http.StatusCode >= 500,
            TimeoutException => true,
            TaskCanceledException => true,
            IOException => true,
            _ => false
        };
    }

    public static bool IsGithubReleaseUrl(this string url)
    {
        return url.Contains("github.com") && url.Contains("releases");
    }

    public static bool IsGithubCommitsUrl(this string url)
    {
        return url.Contains("github.com") && url.Contains("commits");
    }

    public static bool IsGithubUrl(this string url)
    {
        return url.Contains("github.com");
    }

    public static async Task<Release?> GetGithubAssetLatest(this string url, string? token = null)
    {
        if (!url.IsGithubReleaseUrl())
            return null;

        Logger.Debug("Collecting GitHub assets latest for URL: {Url}", url);
        var client = new GitHubClient(new ProductHeaderValue("ZiziBot"));

        if (!string.IsNullOrWhiteSpace(token))
            client.Credentials = new Credentials(token);

        var repoGroup = url.Split("/")[3];
        var repoName = url.Split("/")[4];

        Logger.Debug("Getting GitHub release assets latest for URL: {Url}", url);
        var release = await client.Repository.Release.GetLatest(repoGroup, repoName);

        Logger.Debug("Got Assets for URl: {Url} {Count} item(s)", url, release.Assets.Count);
        return release;
    }

    public static async Task<IReadOnlyList<Release>?> GetGithubAssets(this string url, string? token = null)
    {
        if (!url.IsGithubReleaseUrl())
            return null;

        Logger.Debug("Collecting GitHub assets for URL: {Url}", url);
        var client = new GitHubClient(new ProductHeaderValue("ZiziBot"));

        if (!string.IsNullOrWhiteSpace(token))
            client.Credentials = new Credentials(token);

        var repoGroup = url.Split("/")[3];
        var repoName = url.Split("/")[4];

        Logger.Debug("Getting GitHub release assets for URL: {Url}", url);
        var release = await client.Repository.Release.GetAll(repoGroup, repoName);

        Logger.Debug("Got Assets for URl: {Url} {Count} item(s)", url, release.Count);
        return release;
    }
}