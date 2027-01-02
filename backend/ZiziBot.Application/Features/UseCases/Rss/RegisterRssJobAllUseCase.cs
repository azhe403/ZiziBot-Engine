using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ZiziBot.Application.Features.Hangfire;

namespace ZiziBot.Application.Features.UseCases.Rss;

public class RegisterRssJobAllRequest
{
    public bool ResetStatus { get; set; }
}

public class RegisterRssJobAllUseCase(
    ILogger<RegisterRssJobAllUseCase> logger,
    RegisterRssJobUrlUseCase registerRssJobUrlUseCase,
    DataFacade dataFacade,
    ServiceFacade serviceFacade
)
{
    public async Task<bool> Handle(RegisterRssJobAllRequest request)
    {
        var transactionId = Guid.NewGuid().ToString();

        if (request.ResetStatus)
        {
            var rssSettingsAll = await dataFacade.MongoDb.RssSetting
                .Where(x => x.Status != EventStatus.Deleted)
                .ToListAsync();

            // Every save here is a single write, more than one needs a transaction which a standalone MongoDB server rejects
            foreach (var entity in rssSettingsAll)
            {
                entity.LastErrorMessage = string.Empty;
                entity.Status = EventStatus.Complete;
                await dataFacade.MongoDb.SaveChangesAsync();
            }
        }

        HangfireUtil.RemoveRssJobs();

        var rssSettings = await dataFacade.MongoDb.RssSetting
            .Where(entity => entity.Status == EventStatus.Complete)
            .ToListAsync();

        logger.LogInformation("Registering RSS Jobs. Count: {Count}", rssSettings.Count);

        // Applied to the entities one by one after the parallel part, so every save is a single write
        var changes = new ConcurrentQueue<Action>();

        await rssSettings.ParallelForEachAsync(async rss =>
        {
            // RssUrl is the feed which is actually read, OriginalRssUrl can be a page which is not a feed
            var rssUrl = string.IsNullOrWhiteSpace(rss.RssUrl) ? rss.OriginalRssUrl ?? string.Empty : rss.RssUrl;

            try
            {
                var jobId = await StringUtil.GenerateRssKeyAsync();

                // A GitHub releases feed is not detected, it has no article until the first release
                var isGithubReleaseFeed = rssUrl.IsGithubReleaseUrl() && rssUrl.TrimEnd('/').EndsWith(".atom");
                var newRssUrl = isGithubReleaseFeed ? rssUrl : await rssUrl.DetectRss(throwIfError: true);

                await registerRssJobUrlUseCase.Handle(new RegisterRssJobUrlRequest() {
                    ChatId = rss.ChatId,
                    ThreadId = rss.ThreadId,
                    Url = newRssUrl,
                    JobId = jobId
                });

                changes.Enqueue(() =>
                {
                    rss.RssUrl = newRssUrl;
                    rss.CronJobId = jobId;
                    rss.TransactionId = transactionId;
                });
            }
            catch (Exception e) when (e.IsTransientRssError())
            {
                // Keep the subscription active; the hourly RssRefresh job retries it on the next run.
                changes.Enqueue(() => rss.LastErrorMessage = e.Message);

                logger.LogWarning(e, "Transient error registering RSS Job, will retry on next run. RssUrl: {RssUrl}, ChatId: {ChatId}, ThreadId: {ThreadId}. Message: {Message}",
                    rssUrl, rss.ChatId, rss.ThreadId, e.Message);
            }
            catch (Exception e)
            {
                changes.Enqueue(() =>
                {
                    rss.Status = EventStatus.Inactive;
                    rss.LastErrorMessage = e.Message;
                });

                logger.LogWarning("Error registering RSS Job. RssUrl: {RssUrl}, ChatId: {ChatId}, ThreadId: {ThreadId}. Message: {Message}",
                    rssUrl, rss.ChatId, rss.ThreadId, e.Message);
            }
        });

        foreach (var change in changes)
        {
            change();
            await dataFacade.MongoDb.SaveChangesAsync();
        }

        return true;
    }
}