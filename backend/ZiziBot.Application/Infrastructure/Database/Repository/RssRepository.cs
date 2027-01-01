using Microsoft.EntityFrameworkCore;
using ZiziBot.Application.Infrastructure.Database.MongoDb;
using ZiziBot.Application.Infrastructure.Database.MongoDb.Entities;
using ZiziBot.Application.Infrastructure.WebParser;

namespace ZiziBot.Application.Infrastructure.Database.Repository;

public class RssRepository(MongoDbContext mongoDbContext)
{
    public async Task<RssHistoryEntity?> GetLastRssArticle(long chatId, int? threadId, string articleUrl)
    {
        var lastArticle = await mongoDbContext.RssHistory.AsNoTracking()
            .Where(entity => entity.ChatId == chatId)
            .WhereIf(threadId > 0, entity => entity.ThreadId == threadId)
            .Where(entity => entity.Url == articleUrl)
            .Where(entity => entity.Status == EventStatus.Complete)
            .FirstOrDefaultAsync();

        return lastArticle;
    }

    /// <summary>
    /// Finds the subscription of a chat and thread for any of the URLs, whatever its status is except deleted.
    /// An active one is preferred.
    /// </summary>
    public async Task<RssSettingEntity?> FindSubscription(long chatId, int? threadId, params string[] urls)
    {
        var keys = urls.Select(url => url.ToSubscriptionKey()).ToHashSet();

        var settings = await mongoDbContext.RssSetting
            .Where(entity => entity.ChatId == chatId)
            .Where(entity => entity.Status != EventStatus.Deleted)
            .ToListAsync();

        return settings
            .Where(entity => (entity.ThreadId ?? 0) == (threadId ?? 0))
            .Where(entity => new[] { entity.RssUrl, entity.OriginalRssUrl }
                .Any(url => !string.IsNullOrWhiteSpace(url) && keys.Contains(url.ToSubscriptionKey())))
            .OrderByDescending(entity => entity.Status == EventStatus.Complete)
            .FirstOrDefault();
    }
}
