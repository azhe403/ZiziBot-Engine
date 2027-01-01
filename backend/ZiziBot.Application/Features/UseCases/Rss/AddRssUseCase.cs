using Microsoft.Extensions.Logging;
using ZiziBot.Application.Infrastructure.Database.MongoDb.Entities;

namespace ZiziBot.Application.Features.UseCases.Rss;

public struct AddRssParam
{
    public long ChatId { get; set; }
    public long UserId { get; set; }
    public int ThreadId { get; set; }
    public string Url { get; set; }
}

public class AddRssUseCase(
    ILogger<AddRssUseCase> logger,
    DataFacade dataFacade,
    ServiceFacade serviceFacade
)
{
    public async Task<string> Handle(AddRssParam request)
    {
        logger.LogInformation("Detecting RSS: {Rss}", request.Url);

        var rssUrl = request.Url;
        var isDetected = false;

        try
        {
            rssUrl = await request.Url.DetectRss(throwIfError: true);
            isDetected = true;
        }
        catch (Exception e)
        {
            logger.LogWarning("Could not detect RSS: {Rss}. Message: {Message}", request.Url, e.Message);
        }

        var rssSetting = await dataFacade.Rss.FindSubscription(request.ChatId, request.ThreadId, request.Url, rssUrl);
        var uniqueId = rssSetting?.CronJobId;

        if (string.IsNullOrEmpty(uniqueId))
            uniqueId = await StringUtil.GenerateRssKeyAsync();

        if (rssSetting == null)
        {
            logger.LogDebug("Adding RSS: {Rss}", rssUrl);
            dataFacade.MongoDb.RssSetting.Add(new RssSettingEntity {
                ChatId = request.ChatId,
                RssUrl = rssUrl,
                OriginalRssUrl = rssUrl,
                ThreadId = request.ThreadId,
                UserId = request.UserId,
                CronJobId = uniqueId,
                Status = EventStatus.Complete
            });
        }
        else
        {
            // Already subscribed, so the existing one is activated again with the same job.
            // The stored URL is only replaced by one that is known to be readable.
            if (isDetected)
                rssSetting.RssUrl = rssUrl;
            else
                rssUrl = rssSetting.RssUrl;

            rssSetting.CronJobId = uniqueId;
            rssSetting.Status = EventStatus.Complete;
            rssSetting.LastErrorMessage = string.Empty;
        }

        await serviceFacade.JobService.Register(request.ChatId, request.ThreadId, rssUrl, uniqueId, true);
        await dataFacade.MongoDb.SaveChangesAsync();

        logger.LogInformation("Final RSS: {Rss}", rssUrl);

        return rssUrl;
    }
}
