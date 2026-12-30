using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using ZiggyCreatures.Caching.Fusion;
using ZiziBot.Application.Common.Dtos;
using ZiziBot.Application.Common.Types;
using ZiziBot.Application.Infrastructure.Config;
using ZiziBot.Application.Infrastructure.Database.Service;

namespace ZiziBot.Tests.Features;

public class CacheServiceTests(CacheService cacheService)
{
    [Fact]
    public async Task WriteToCache()
    {
        var testData1 = "testData1";

        var cacheData1 = await cacheService.GetOrSetAsync(cacheKey: "test", action: () => Task.FromResult(testData1));
        testData1.ShouldBeEquivalentTo(cacheData1);

        var guidData = Guid.NewGuid();
        var cacheGuid = await cacheService.GetOrSetAsync(cacheKey: "test-guid", action: () => Task.FromResult(guidData));
        guidData.ShouldBeEquivalentTo(cacheGuid);
    }

    [Fact]
    public async Task GetSetV2()
    {
        await cacheService.GetOrSetAsync(
            cacheKey: "a",
            action: async () =>
            {
                await Task.Delay(0);
                return new AntiSpamDto();
            }
        );
    }

    [Fact]
    public async Task RefreshesValueAfterStaleTime()
    {
        var service = CreateFusionCacheService();
        var calls = 0;
        Task<int> Read() => service.GetOrSetAsync("stale-refresh", () => Task.FromResult(++calls), staleAfter: "1s", expireAfter: "1h");

        (await Read()).ShouldBe(1);
        (await Read()).ShouldBe(1);

        await Task.Delay(TimeSpan.FromSeconds(1.5), TestContext.Current.CancellationToken);

        (await Read()).ShouldBe(2);
    }

    [Fact]
    public async Task ReusesStaleValueWhenRefreshFails()
    {
        var service = CreateFusionCacheService();
        var fail = false;
        Task<string> Read() => service.GetOrSetAsync(
            "stale-fallback",
            () => fail ? throw new InvalidOperationException("source down") : Task.FromResult("value"),
            staleAfter: "1s",
            expireAfter: "1h",
            throwIfError: true
        );

        (await Read()).ShouldBe("value");

        fail = true;
        await Task.Delay(TimeSpan.FromSeconds(1.5), TestContext.Current.CancellationToken);

        (await Read()).ShouldBe("value");
    }

    private static CacheService CreateFusionCacheService() => new(
        NullLogger<CacheService>.Instance,
        Options.Create(new CacheConfig()),
        null!,
        new FusionCache(new FusionCacheOptions())
    );
}
