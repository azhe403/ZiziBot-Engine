using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using CacheTower;
using CacheTower.Providers.Memory;
using Hangfire;
using Hangfire.InMemory;
using Hangfire.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.ValueGeneration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using Telegram.Bot;
using Xunit;
using ZiggyCreatures.Caching.Fusion;
using ZiziBot.Application.Common.Constants;
using ZiziBot.Application.Common.Enums;
using ZiziBot.Application.Infrastructure.Config;
using ZiziBot.Application.Features.UseCases.Rss;
using ZiziBot.Application.Infrastructure.Database.MongoDb;
using ZiziBot.Application.Infrastructure.Database.MongoDb.Entities;
using ZiziBot.Application.Infrastructure.Database.Repository;
using ZiziBot.Application.Infrastructure.Database.Service;
using ZiziBot.Application.Services;
using ZiziBot.Application.Services.Facades;
using Environment = System.Environment;

namespace ZiziBot.Tests.UseCase;

/// <summary>
/// Uses a local feed and a fake Telegram API, so nothing is sent to a real chat.
/// Data is kept in memory, unless RSS_TEST_MONGODB_CONNECTION_STRING points to a disposable MongoDB server.
/// </summary>
public class FetchRssUseCaseTests : IAsyncLifetime
{
    private const long ChatId = -100123;

    // The static RecurringJob keeps the storage it saw first, so every test shares this one
    private static readonly InMemoryStorage JobStore = new();

    private static readonly string? MongoServer = Environment.GetEnvironmentVariable("RSS_TEST_MONGODB_CONNECTION_STRING");

    private readonly string _dbName = $"rss_test_{Guid.NewGuid():N}";
    private readonly FakeTelegram _telegram = new();
    private readonly HttpListener _feedServer = new();
    private string _feedUrl = "";
    private int _articleCount = 1;
    private bool _failHistorySave;
    private string _feedTitle = "Feed";
    private Func<Task>? _beforeHistorySave;
    private readonly List<string> _requestedPaths = [];

    public async ValueTask InitializeAsync()
    {
        // MongoDbContext refuses to be created without it, the tests never connect to this address
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(Env.MONGODB_CONNECTION_STRING)))
            Environment.SetEnvironmentVariable(Env.MONGODB_CONNECTION_STRING, "mongodb://localhost:1/unused");

        JobStorage.Current = JobStore;

        var port = GetFreePort();
        _feedUrl = $"http://127.0.0.1:{port}/feed";
        _feedServer.Prefixes.Add($"http://127.0.0.1:{port}/");
        _feedServer.Start();
        _ = ServeFeed();

        await using var db = CreateDb();
        db.BotSettings.Add(new BotSettingsEntity { Id = ObjectId.GenerateNewId(), Name = "Main", Token = "123456:fake", Status = EventStatus.Complete });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        db.FeatureFlag.Add(new FeatureFlagEntity { Id = ObjectId.GenerateNewId(), Name = Flag.RSS_BROADCASTER, IsEnabled = true, Status = EventStatus.Complete });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        db.RssSetting.Add(new RssSettingEntity { Id = ObjectId.GenerateNewId(), ChatId = ChatId, ThreadId = 0, RssUrl = _feedUrl, Status = EventStatus.Complete });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        _feedServer.Close();
        await using var db = CreateDb();
        await db.Database.EnsureDeletedAsync();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task SentArticles_AreRecordedAndNotSentAgain(int articleCount)
    {
        _articleCount = articleCount;

        await Ignoring(RunJob);
        await Ignoring(RunJob);

        _telegram.Sent.Count.ShouldBe(articleCount);

        await using var db = CreateDb();
        var history = await db.RssHistory.AsNoTracking().ToListAsync(TestContext.Current.CancellationToken);
        history.Count.ShouldBe(articleCount);
        history.ShouldAllBe(x => x.HistoryType == HistoryType.Success && x.ChatId == ChatId && x.RssUrl == _feedUrl);
        history.Select(x => x.Url).Distinct().Count().ShouldBe(articleCount);

        var setting = await db.RssSetting.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);
        setting.LastSuccessDate.ShouldNotBeNull();
    }

    [Fact]
    public async Task OnlyNewArticle_IsSentOnNextRun()
    {
        await Ignoring(RunJob);
        _articleCount = 2;
        await Ignoring(RunJob);

        _telegram.Sent.Count.ShouldBe(2);
        _telegram.Sent.Count(x => x.Contains("article-2")).ShouldBe(1);
    }

    [Fact]
    public async Task HistoryThatCannotBeSaved_DoesNotSendArticle()
    {
        _failHistorySave = true;

        await Ignoring(RunJob);
        await Ignoring(RunJob);

        _telegram.Sent.ShouldBeEmpty();
    }

    [Fact]
    public async Task MissingThread_FallsBackAndIsRecordedOnce()
    {
        _telegram.Reply = body => body.Contains("message_thread_id") ? "Bad Request: message thread not found" : null;

        await Ignoring(() => RunJob(threadId: 5));
        await Ignoring(() => RunJob(threadId: 5));

        _telegram.Sent.Count.ShouldBe(1);
    }

    [Fact]
    public async Task FailedFallback_IsNotRecordedAsSent()
    {
        _telegram.Reply = body => body.Contains("message_thread_id") ? "Bad Request: message thread not found" : "Too Many Requests";
        await Ignoring(() => RunJob(threadId: 5));

        _telegram.Reply = _ => null;
        await Ignoring(() => RunJob(threadId: 5));

        _telegram.Sent.Count.ShouldBe(1);
    }

    [Fact]
    public async Task RejectedArticle_IsSentOnNextRun()
    {
        _telegram.Reply = _ => "Too Many Requests";
        await Ignoring(RunJob);

        _telegram.Reply = _ => null;
        await Ignoring(RunJob);
        await Ignoring(RunJob);

        _telegram.Sent.Count.ShouldBe(1);
    }

    // Telegram never received these, so the article is sent on the next run and the subscription keeps running
    [Theory]
    [InlineData(HttpRequestError.NameResolutionError, SocketError.HostNotFound)]
    [InlineData(HttpRequestError.ConnectionError, SocketError.ConnectionRefused)]
    [InlineData(HttpRequestError.SecureConnectionError, null)]
    public async Task ArticleThatNeverReachedTelegram_IsSentOnNextRun(HttpRequestError error, SocketError? socketError)
    {
        _telegram.Fault = _ => HttpFailure(error, socketError);

        await RunJob();

        _telegram.Attempts.ShouldBe(1);
        await using (var db = CreateDb())
        {
            (await db.RssHistory.CountAsync(TestContext.Current.CancellationToken)).ShouldBe(0);
            (await db.RssSetting.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken)).Status.ShouldBe(EventStatus.Complete);
        }

        _telegram.Fault = _ => null;
        await RunJob();

        _telegram.Sent.Count.ShouldBe(1);
    }

    // Telegram may have received these, so the article must not be sent again
    [Theory]
    [InlineData(HttpRequestError.ConnectionError, SocketError.ConnectionReset)]
    [InlineData(HttpRequestError.ResponseEnded, null)]
    [InlineData(HttpRequestError.ConnectionError, null)]
    public async Task ArticleThatMayHaveReachedTelegram_IsNotSentAgain(HttpRequestError error, SocketError? socketError)
    {
        _telegram.Fault = _ => HttpFailure(error, socketError);

        await Ignoring(RunJob);
        await Ignoring(RunJob);

        _telegram.Attempts.ShouldBe(1);
        _telegram.Sent.ShouldBeEmpty();

        await using var db = CreateDb();
        var history = await db.RssHistory.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);
        history.HistoryType.ShouldBe(HistoryType.Success);

        var setting = await db.RssSetting.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);
        setting.Status.ShouldBe(EventStatus.Complete);
    }

    [Fact]
    public async Task TimedOutArticle_IsNotSentAgain()
    {
        _telegram.Fault = _ => new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout");

        await Ignoring(RunJob);
        await Ignoring(RunJob);

        _telegram.Attempts.ShouldBe(1);
        _telegram.Sent.ShouldBeEmpty();
    }

    // Feed order is newest first, so article-2 is the first one processed
    [Fact]
    public async Task ArticleRejectedAsBadContent_IsSkipped_AndLaterArticleIsSent()
    {
        _articleCount = 2;
        _telegram.Reply = body => body.Contains("article-2") ? "Bad Request: can't parse entities: Unsupported start tag" : null;

        await RunJob();

        _telegram.Attempts.ShouldBe(2);
        _telegram.Sent.Count.ShouldBe(1);
        _telegram.Sent[0].ShouldContain("article-1");

        // Recorded as failed, so the next run does not try it again
        await RunJob();
        _telegram.Attempts.ShouldBe(2);

        await using var db = CreateDb();
        var history = await db.RssHistory.AsNoTracking().ToListAsync(TestContext.Current.CancellationToken);
        history.Single(x => x.Url == "https://example.com/article-2").HistoryType.ShouldBe(HistoryType.Error);
        history.Single(x => x.Url == "https://example.com/article-1").HistoryType.ShouldBe(HistoryType.Success);

        var setting = await db.RssSetting.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);
        setting.Status.ShouldBe(EventStatus.Complete);
    }

    [Theory]
    [InlineData("Too Many Requests")]
    [InlineData("Internal Server Error")]
    public async Task TemporaryRejection_StopsRun_AndSendsOnNextRun(string error)
    {
        _articleCount = 2;
        _telegram.Reply = body => body.Contains("article-2") ? error : null;

        await RunJob();

        // Stopped at the failing article, so the article behind it is not sent before it
        _telegram.Attempts.ShouldBe(1);
        _telegram.Sent.ShouldBeEmpty();

        await using (var db = CreateDb())
        {
            (await db.RssHistory.AsNoTracking().CountAsync(x => x.Url != null, TestContext.Current.CancellationToken)).ShouldBe(0);
        }

        _telegram.Reply = _ => null;
        await RunJob();

        _telegram.Sent.Count.ShouldBe(2);
        _telegram.Sent[0].ShouldContain("article-2");
    }

    [Fact]
    public async Task ChatProblem_DisablesSubscription_AndStopsRun()
    {
        _articleCount = 2;
        _telegram.Reply = _ => "Bad Request: chat not found";

        await RunJob();

        _telegram.Attempts.ShouldBe(1);
        _telegram.Sent.ShouldBeEmpty();

        await using var db = CreateDb();
        var setting = await db.RssSetting.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);
        setting.Status.ShouldBe(EventStatus.InProgress);
    }

    [Fact]
    public async Task TooLongArticle_IsSentWithTitleAndLinkOnly()
    {
        // The feed title is the first line of the full message only, so the shortened message is short enough
        _feedTitle = new string('F', 1500);

        _telegram.Reply = body => body.Length > 1000 ? "Bad Request: message is too long" : null;

        await RunJob();

        // The full article is rejected, then the title and link are sent
        _telegram.Attempts.ShouldBe(2);
        _telegram.Sent.Count.ShouldBe(1);
        _telegram.Sent[0].ShouldContain("Article 1");
        _telegram.Sent[0].ShouldNotContain("FFFFFFFF");

        await using var check = CreateDb();
        var history = await check.RssHistory.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);
        history.HistoryType.ShouldBe(HistoryType.Success);
    }

    [Fact]
    public async Task TooLongArticle_WhoseShortVersionIsAlsoRejected_IsSkipped()
    {
        _articleCount = 2;
        _telegram.Reply = body => body.Contains("article-2") ? "Bad Request: message is too long" : null;

        await RunJob();

        // article-2 in full, article-2 shortened, then article-1
        _telegram.Attempts.ShouldBe(3);
        _telegram.Sent.Count.ShouldBe(1);
        _telegram.Sent[0].ShouldContain("article-1");

        await RunJob();
        _telegram.Attempts.ShouldBe(3);
    }

    [Fact]
    public async Task DuplicateSubscriptions_DeliverEachArticleOnce()
    {
        _articleCount = 3;
        await AddDuplicateSubscription();

        // One run for each subscription
        await RunJob();
        await RunJob();

        _telegram.Sent.Count.ShouldBe(3);
        await ShouldKeepBothSubscriptionsActive();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task DuplicateSubscriptions_RunningAtTheSameTime_DeliverEachArticleOnce(int articleCount)
    {
        _articleCount = articleCount;
        await AddDuplicateSubscription();

        // Both jobs found the first article unsent, before either of them records it
        HoldFirstHistorySaves(jobs: 2);
        await Task.WhenAll(RunJob(), RunJob());

        _telegram.Sent.Count.ShouldBe(articleCount);

        await using (var db = CreateDb())
        {
            var history = await db.RssHistory.AsNoTracking().ToListAsync(TestContext.Current.CancellationToken);
            history.Count.ShouldBe(articleCount);
            history.ShouldAllBe(x => x.HistoryType == HistoryType.Success);
        }

        await ShouldKeepBothSubscriptionsActive();
    }

    [Fact]
    public async Task OtherThread_StillGetsTheArticle()
    {
        HoldFirstHistorySaves(jobs: 2);
        await Task.WhenAll(RunJob(threadId: 5), RunJob(threadId: 6));

        _telegram.Sent.Count.ShouldBe(2);
    }

    private async Task AddDuplicateSubscription()
    {
        await using var db = CreateDb();
        db.RssSetting.Add(new RssSettingEntity { Id = ObjectId.GenerateNewId(), ChatId = ChatId, ThreadId = 0, RssUrl = _feedUrl, Status = EventStatus.Complete });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    private async Task ShouldKeepBothSubscriptionsActive()
    {
        await using var db = CreateDb();
        var settings = await db.RssSetting.AsNoTracking().ToListAsync(TestContext.Current.CancellationToken);
        settings.Count.ShouldBe(2);
        settings.ShouldAllBe(x => x.Status == EventStatus.Complete);
    }

    private void HoldFirstHistorySaves(int jobs)
    {
        var arrived = 0;
        var allArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        _beforeHistorySave = () =>
        {
            if (Interlocked.Increment(ref arrived) == jobs)
                allArrived.SetResult();

            return allArrived.Task.WaitAsync(TimeSpan.FromSeconds(30));
        };
    }

    private static HttpRequestException HttpFailure(HttpRequestError error, SocketError? socketError) =>
        new(error, "Transport failure", socketError is { } code ? new SocketException((int)code) : new IOException("Transport failure"));

    [Fact]
    public async Task UnreachableChat_DisablesSubscriptionAndRecordsOnlyTheError()
    {
        _telegram.Reply = _ => "Bad Request: chat not found";

        await RunJob();

        await using var db = CreateDb();
        var history = await db.RssHistory.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);
        history.HistoryType.ShouldBe(HistoryType.Error);

        var setting = await db.RssSetting.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);
        setting.Status.ShouldBe(EventStatus.InProgress);
    }

    // "/page" answers with an HTML page, its feed is at "/page/feed", like a releases page and its .atom feed
    [Fact]
    public async Task UnparsableFeed_IsReplacedByTheDetectedFeed_AndRead()
    {
        var jobId = await ReplaceSubscription(Url("/page"));

        await RunJob(Url("/page"));

        _telegram.Sent.Count.ShouldBe(1);

        var setting = await SingleSetting();
        setting.RssUrl.ShouldBe(Url("/page/feed"));
        setting.OriginalRssUrl.ShouldBe(Url("/page"));
        setting.Status.ShouldBe(EventStatus.Complete);
        setting.LastSuccessDate.ShouldNotBeNull();
        JobUrl(jobId).ShouldBe(Url("/page/feed"));
    }

    [Fact]
    public async Task ChangedFeedUrl_DoesNotResendArticles()
    {
        await RunJob();
        await ReplaceSubscription(Url("/page"));

        await RunJob(Url("/page"));

        (await SingleSetting()).RssUrl.ShouldBe(Url("/page/feed"));
        _telegram.Sent.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData("/busy")]
    [InlineData("/broken")]
    [InlineData("/missing")]
    public async Task HttpFailure_DoesNotDetectAnotherFeed(string path)
    {
        await ReplaceSubscription(Url(path));

        await Ignoring(() => RunJob(Url(path)));

        _requestedPaths.ShouldAllBe(x => x == path);
        (await SingleSetting()).RssUrl.ShouldBe(Url(path));
        _telegram.Sent.ShouldBeEmpty();
    }

    [Fact]
    public async Task UnparsableFeed_WithoutAnyReadableFeed_KeepsItsUrl_AndDetectsOnce()
    {
        await ReplaceSubscription(Url("/html"));

        await RunJob(Url("/html"));

        // Detection stops after one round, none of the candidates can be fixed by retrying
        _requestedPaths.Count(x => x == "/html/feed").ShouldBe(1);
        var setting = await SingleSetting();
        setting.RssUrl.ShouldBe(Url("/html"));
        setting.Status.ShouldBe(EventStatus.InProgress);
    }

    [Fact]
    public async Task Refresh_RegistersTheStoredFeedUrl_NotTheOriginalPage()
    {
        await ReplaceSubscription(Url("/feed"), originalUrl: Url("/html"));
        await AddSubscription(Url("/page"), originalUrl: Url("/page"), status: EventStatus.InProgress);

        await using var db = CreateDb();
        var useCase = new RegisterRssJobAllUseCase(
            NullLogger<RegisterRssJobAllUseCase>.Instance,
            new RegisterRssJobUrlUseCase(NullLogger<RegisterRssJobUrlUseCase>.Instance, null!),
            CreateDataFacade(db),
            null!
        );

        await useCase.Handle(new ZiziBot.Application.Features.UseCases.Rss.RegisterRssJobAllRequest { ResetStatus = true });

        await using var check = CreateDb();
        var settings = await check.RssSetting.AsNoTracking().ToListAsync(TestContext.Current.CancellationToken);
        settings.ShouldAllBe(x => x.Status == EventStatus.Complete);

        var readable = settings.Single(x => x.OriginalRssUrl == Url("/html"));
        readable.RssUrl.ShouldBe(Url("/feed"));
        JobUrl(readable.CronJobId!).ShouldBe(Url("/feed"));

        var healed = settings.Single(x => x.OriginalRssUrl == Url("/page"));
        healed.RssUrl.ShouldBe(Url("/page/feed"));
        JobUrl(healed.CronJobId!).ShouldBe(Url("/page/feed"));
    }

    [Theory]
    [InlineData("/page", EventStatus.Complete)]
    [InlineData("/page", EventStatus.InProgress)]
    [InlineData("/page/feed", EventStatus.InProgress)]
    [InlineData("/page/feed/", EventStatus.Inactive)]
    public async Task AddingAnExistingSubscription_DoesNotCreateAnother(string input, EventStatus status)
    {
        var jobId = await ReplaceSubscription(Url("/page/feed"), originalUrl: Url("/page"), status: status);

        var result = await AddRss(Url(input), threadId: 0);

        var setting = await SingleSetting();
        setting.Status.ShouldBe(EventStatus.Complete);
        setting.CronJobId.ShouldBe(jobId);
        setting.OriginalRssUrl.ShouldBe(Url("/page"));
        setting.RssUrl.ShouldBe(result);
        JobUrl(jobId).ShouldBe(result);
    }

    [Fact]
    public async Task AddingTheSameFeed_ToAnotherThread_CreatesASubscription()
    {
        await AddRss(Url("/feed"), threadId: 5);

        await using var db = CreateDb();
        (await db.RssSetting.CountAsync(TestContext.Current.CancellationToken)).ShouldBe(2);
    }

    private string Url(string path) => new Uri(new Uri(_feedUrl), path).ToString();

    private async Task<string> ReplaceSubscription(string url, string? originalUrl = null, EventStatus status = EventStatus.Complete)
    {
        await using var db = CreateDb();
        var setting = await db.RssSetting.SingleAsync(TestContext.Current.CancellationToken);
        setting.RssUrl = url;
        setting.OriginalRssUrl = originalUrl ?? url;
        setting.Status = status;
        setting.CronJobId = $"RSS:{Guid.NewGuid():N}";
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        return setting.CronJobId;
    }

    private async Task AddSubscription(string url, string originalUrl, EventStatus status)
    {
        await using var db = CreateDb();
        db.RssSetting.Add(new RssSettingEntity { Id = ObjectId.GenerateNewId(), ChatId = ChatId, ThreadId = 0, RssUrl = url, OriginalRssUrl = originalUrl, Status = status });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    private async Task<RssSettingEntity> SingleSetting()
    {
        await using var db = CreateDb();
        return await db.RssSetting.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);
    }

    private static string? JobUrl(string jobId)
    {
        using var connection = JobStore.GetConnection();
        var job = connection.GetRecurringJobs().Single(x => x.Id == jobId).Job;

        return job.Args.OfType<string>().Single();
    }

    private async Task<string> AddRss(string url, int threadId)
    {
        await using var db = CreateDb();
        var serviceFacade = new ServiceFacade(null!, null!, null!, new JobService(NullLogger<JobService>.Instance),
            null!, null!, null!, null!, null!, null!, null!, null!, null!, null!);

        var useCase = new AddRssUseCase(NullLogger<AddRssUseCase>.Instance, CreateDataFacade(db), serviceFacade);

        return await useCase.Handle(new AddRssParam { ChatId = ChatId, ThreadId = threadId, Url = url });
    }

    private static DataFacade CreateDataFacade(TestDbContext db) =>
        new(null!, db, null!, null!, null!, null!, null!, null!, new RssRepository(db), null!, null!, null!);

    private Task RunJob() => RunJob(threadId: 0);

    private Task RunJob(string url) => RunJob(threadId: 0, url);

    // Every Hangfire run gets its own scope, so every run here gets its own DbContext and cache
    private async Task RunJob(int threadId, string? url = null)
    {
        await using var db = CreateDb();
        using var fusionCache = new FusionCache(new FusionCacheOptions());
        await using var cacheStack = new CacheStack(null, new CacheStackOptions([new MemoryCacheLayer()]));
        var cache = new CacheService(NullLogger<CacheService>.Instance, Options.Create(new CacheConfig { CacheEngine = CacheEngine.FusionCache }), cacheStack, fusionCache);
        var flags = new FeatureFlagRepository(NullLogger<FeatureFlagRepository>.Instance, db, new CacheProvider(cache));

        var useCase = new FetchRssUseCase(
            NullLogger<FetchRssUseCase>.Instance,
            db,
            new BotRepository(NullLogger<BotRepository>.Instance, db, cache),
            flags,
            new RssRepository(db),
            new ReadRssUseCase(NullLogger<ReadRssUseCase>.Instance, cache, db, null!, flags, null!),
            new RegisterRssJobUrlUseCase(NullLogger<RegisterRssJobUrlUseCase>.Instance, null!),
            new FakeTelegramFactory(_telegram)
        );

        await useCase.Handle(ChatId, threadId, url ?? _feedUrl);
    }

    // Hangfire logs a failing job and runs it again later
    private static async Task Ignoring(Func<Task> job)
    {
        try
        {
            await job();
        }
        catch (Exception e)
        {
            TestContext.Current.TestOutputHelper?.WriteLine($"Job failed: {e.GetType().Name}: {e.Message}");
        }
    }

    private TestDbContext CreateDb() => new(_dbName, () => _failHistorySave, () => _beforeHistorySave?.Invoke() ?? Task.CompletedTask);

    private static int GetFreePort()
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private async Task ServeFeed()
    {
        while (_feedServer.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await _feedServer.GetContextAsync();
            }
            catch (Exception)
            {
                return;
            }

            var path = context.Request.Url!.AbsolutePath;
            _requestedPaths.Add(path);

            var status = path.Split('/')[1] switch {
                "busy" => 429,
                "broken" => 503,
                "missing" => 404,
                _ => 200
            };

            if (status != 200)
            {
                context.Response.StatusCode = status;
                context.Response.Close();
                continue;
            }

            if (path == "/page" || path.StartsWith("/html"))
            {
                context.Response.ContentType = "text/html";
                await context.Response.OutputStream.WriteAsync("<!DOCTYPE html><html><head><meta charset></head><body></body></html>"u8.ToArray());
                context.Response.Close();
                continue;
            }

            var items = Enumerable.Range(1, _articleCount).Reverse().Select(i =>
                $"<item><title>Article {i}</title><link>https://example.com/article-{i}</link><description>Text</description><pubDate>Sun, 27 Dec 2026 10:00:00 GMT</pubDate></item>");
            var xml = $"""<?xml version="1.0" encoding="utf-8"?><rss version="2.0"><channel><title>{_feedTitle}</title><link>https://example.com</link><description>d</description>{string.Concat(items)}</channel></rss>""";

            context.Response.ContentType = "application/rss+xml";
            await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(xml));
            context.Response.Close();
        }
    }

    private sealed class TestDbContext(string dbName, Func<bool> failHistorySave, Func<Task> beforeHistorySave) : MongoDbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        {
            if (string.IsNullOrEmpty(MongoServer))
                optionsBuilder.UseInMemoryDatabase(dbName).ConfigureWarnings(x => x.Ignore(InMemoryEventId.TransactionIgnoredWarning));
            else
            {
                // Every test uses its own database, which EF counts as one more service provider
                optionsBuilder.UseMongoDB(MongoServer, dbName)
                    .ConfigureWarnings(x => x.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
            }
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);

            if (!string.IsNullOrEmpty(MongoServer))
                return;

            // Their nested types have no key, which only the in-memory provider rejects
            modelBuilder.Ignore<TonjooAwbEntity>().Ignore<BinderByteCheckAwbEntity>();

            // The MongoDB provider generates these ids, the in-memory one does not
            modelBuilder.Entity<RssHistoryEntity>().Property(x => x.Id).HasValueGenerator<ObjectIdGenerator>();
        }

        public override async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            var changes = ChangeTracker.Entries().Where(x => x.State is EntityState.Added or EntityState.Modified or EntityState.Deleted).ToList();

            if (failHistorySave() && changes.Any(x => x.Entity is RssHistoryEntity))
                throw new DbUpdateException("History cannot be saved");

            // The provider wraps more than one write in a transaction, a standalone MongoDB server rejects it
            if (string.IsNullOrEmpty(MongoServer) && changes.Count > 1)
                throw new NotSupportedException("Standalone servers do not support transactions.");

            if (changes.Any(x => x is { State: EntityState.Added, Entity: RssHistoryEntity }))
                await beforeHistorySave();

            return await base.SaveChangesAsync(cancellationToken);
        }
    }

    private sealed class ObjectIdGenerator : ValueGenerator<ObjectId>
    {
        public override bool GeneratesTemporaryValues => false;
        public override ObjectId Next(EntityEntry entry) => ObjectId.GenerateNewId();
    }

    private sealed class CacheProvider(CacheService cache) : IServiceProvider
    {
        public object GetService(Type serviceType) => cache;
    }

    private sealed class FakeTelegramFactory(FakeTelegram telegram) : TelegramBotClientFactory
    {
        public override ITelegramBotClient Create(string token) => new TelegramBotClient(token, new HttpClient(telegram, disposeHandler: false));
    }

    private sealed class FakeTelegram : HttpMessageHandler
    {
        public List<string> Sent { get; } = [];
        public int Attempts { get; private set; }
        public Func<string, string?> Reply { get; set; } = _ => null;

        // Thrown by the transport instead of answering, like a timeout or a failed connection
        public Func<string, Exception?> Fault { get; set; } = _ => null;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            Attempts++;

            if (Fault(body) is { } fault)
                throw fault;

            var error = Reply(body);

            if (error == null)
            {
                lock (Sent)
                    Sent.Add(body);
            }

            var errorCode = ErrorCodeOf(error);

            return new HttpResponseMessage(error == null ? HttpStatusCode.OK : (HttpStatusCode)errorCode)
            {
                Content = new StringContent(error == null
                    ? $$"""{"result":{"chat":{"id":{{ChatId}},"type":"supergroup"},"message_id":{{Sent.Count}},"date":1},"ok":true}"""
                    : $$"""{"ok":false,"error_code":{{errorCode}},"description":"{{error}}"}""", Encoding.UTF8, "application/json")
            };
        }

        // Same codes as the real API: rate limits are 429, server problems are 5xx, rejected content is 400
        private static int ErrorCodeOf(string? error) =>
            error == null ? 200
            : error.StartsWith("Too Many Requests") ? 429
            : error.StartsWith("Internal Server Error") ? 500
            : 400;
    }
}
