using System.Net;
using System.Text;
using CacheTower;
using CacheTower.Providers.Memory;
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
using Environment = System.Environment;

namespace ZiziBot.Tests.UseCase;

/// <summary>
/// Uses a local feed and a fake Telegram API, so nothing is sent to a real chat.
/// Data is kept in memory, unless RSS_TEST_MONGODB_CONNECTION_STRING points to a disposable MongoDB server.
/// </summary>
public class FetchRssUseCaseTests : IAsyncLifetime
{
    private const long ChatId = -100123;

    private static readonly string? MongoServer = Environment.GetEnvironmentVariable("RSS_TEST_MONGODB_CONNECTION_STRING");

    private readonly string _dbName = $"rss_test_{Guid.NewGuid():N}";
    private readonly FakeTelegram _telegram = new();
    private readonly HttpListener _feedServer = new();
    private string _feedUrl = "";
    private int _articleCount = 1;
    private bool _failHistorySave;

    public async ValueTask InitializeAsync()
    {
        // MongoDbContext refuses to be created without it, the tests never connect to this address
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(Env.MONGODB_CONNECTION_STRING)))
            Environment.SetEnvironmentVariable(Env.MONGODB_CONNECTION_STRING, "mongodb://localhost:1/unused");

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

    private Task RunJob() => RunJob(threadId: 0);

    // Every Hangfire run gets its own scope, so every run here gets its own DbContext and cache
    private async Task RunJob(int threadId)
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
            new FakeTelegramFactory(_telegram)
        );

        await useCase.Handle(ChatId, threadId, _feedUrl);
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

    private TestDbContext CreateDb() => new(_dbName, () => _failHistorySave);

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

            var items = Enumerable.Range(1, _articleCount).Reverse().Select(i =>
                $"<item><title>Article {i}</title><link>https://example.com/article-{i}</link><description>Text</description><pubDate>Sun, 27 Dec 2026 10:00:00 GMT</pubDate></item>");
            var xml = $"""<?xml version="1.0" encoding="utf-8"?><rss version="2.0"><channel><title>Feed</title><link>https://example.com</link><description>d</description>{string.Concat(items)}</channel></rss>""";

            context.Response.ContentType = "application/rss+xml";
            await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(xml));
            context.Response.Close();
        }
    }

    private sealed class TestDbContext(string dbName, Func<bool> failHistorySave) : MongoDbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        {
            if (string.IsNullOrEmpty(MongoServer))
                optionsBuilder.UseInMemoryDatabase(dbName).ConfigureWarnings(x => x.Ignore(InMemoryEventId.TransactionIgnoredWarning));
            else
                optionsBuilder.UseMongoDB(MongoServer, dbName);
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

        public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            var changes = ChangeTracker.Entries().Where(x => x.State is EntityState.Added or EntityState.Modified or EntityState.Deleted).ToList();

            if (failHistorySave() && changes.Any(x => x.Entity is RssHistoryEntity))
                throw new DbUpdateException("History cannot be saved");

            // The provider wraps more than one write in a transaction, a standalone MongoDB server rejects it
            if (string.IsNullOrEmpty(MongoServer) && changes.Count > 1)
                throw new NotSupportedException("Standalone servers do not support transactions.");

            return base.SaveChangesAsync(cancellationToken);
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
        public Func<string, string?> Reply { get; set; } = _ => null;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            var error = Reply(body);

            if (error == null)
                Sent.Add(body);

            return new HttpResponseMessage(error == null ? HttpStatusCode.OK : HttpStatusCode.BadRequest)
            {
                Content = new StringContent(error == null
                    ? $$"""{"result":{"chat":{"id":{{ChatId}},"type":"supergroup"},"message_id":{{Sent.Count}},"date":1},"ok":true}"""
                    : $$"""{"ok":false,"error_code":400,"description":"{{error}}"}""", Encoding.UTF8, "application/json")
            };
        }
    }
}
