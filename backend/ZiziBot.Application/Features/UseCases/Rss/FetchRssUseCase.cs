using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using ZiziBot.Application.Common.Types;
using ZiziBot.Application.Infrastructure.Database.MongoDb;
using ZiziBot.Application.Infrastructure.Database.MongoDb.Entities;
using ZiziBot.Application.Features.Hangfire;
using ZiziBot.Application.Infrastructure.WebParser;

namespace ZiziBot.Application.Features.UseCases.Rss;

public sealed class FetchRssUseCase(
    ILogger<FetchRssUseCase> logger,
    MongoDbContext mongoDbContext,
    BotRepository botRepository,
    FeatureFlagRepository featureFlagRepository,
    RssRepository rssRepository,
    ReadRssUseCase readRssUseCase,
    RegisterRssJobUrlUseCase registerRssJobUrlUseCase,
    TelegramBotClientFactory telegramBotClientFactory
)
{
    public async Task<bool> Handle(long chatId, int? threadId, string rssUrl)
    {
        if (!await featureFlagRepository.IsEnabled(Flag.RSS_BROADCASTER))
            return true;

        logger.LogInformation("Processing RSS Url: {Url}", rssUrl);
        var sentMessage = new Message();
        var trxId = Guid.CreateVersion7().ToString();
        var botSettings = await botRepository.GetBotMain();

        try
        {
            var botClient = telegramBotClientFactory.Create(botSettings.Token);
            ReadRssResponse feed;

            try
            {
                feed = await readRssUseCase.Handle(rssUrl);
            }
            catch (Exception exception) when (!exception.IsTransientRssError())
            {
                var readableUrl = await FindReadableFeed(rssUrl);

                if (readableUrl == null)
                    throw;

                logger.LogInformation("RSS Url changed for ChatId: {ChatId}. From: {Url} To: {NewUrl}", chatId, rssUrl, readableUrl);
                await ChangeFeedUrl(chatId, threadId, rssUrl, readableUrl);

                rssUrl = readableUrl;
                feed = await readRssUseCase.Handle(rssUrl);
            }

            if (feed.Items.IsEmpty())
            {
                logger.LogWarning("No RSS article found for ChatId: {ChatId}. Url: {Url}", chatId, rssUrl);
                return true;
            }

            foreach (var latestArticle in feed.Items.Take(3))
            {
                var latestHistory = await rssRepository.GetLastRssArticle(chatId, threadId, latestArticle.Link);

                if (latestHistory != null)
                {
                    logger.LogDebug("Article for ChatId: {ChatId} is already sent: {Url}", chatId, latestHistory.Url);
                    continue;
                }

                // Every save here is a single write, more than one needs a transaction which a standalone MongoDB server rejects.
                // Saved before sending, so an article is never sent when it cannot be recorded.
                var history = new RssHistoryEntity {
                    // Same id for the same article in a chat and thread, so only one job can record and send it
                    Id = ArticleClaimId(chatId, threadId, latestArticle.Link),
                    ChatId = chatId,
                    ThreadId = threadId,
                    RssUrl = rssUrl,
                    Title = latestArticle.Title,
                    Url = latestArticle.Link,
                    Author = latestArticle.Author,
                    PublishDate = latestArticle.PublishDate,
                    Status = EventStatus.Complete,
                    CreatedDate = DateTime.UtcNow,
                    UpdatedDate = DateTime.UtcNow,
                    HistoryType = HistoryType.Success,
                    HistoryTypeName = nameof(HistoryType.Success),
                    TransactionId = trxId
                };

                // Another subscription to this feed can be running now, and stops this run from sending the following articles before it
                if (!await TryClaimArticle(history))
                {
                    logger.LogDebug("Article for ChatId: {ChatId} is being sent by another job: {Url}", chatId, latestArticle.Link);
                    break;
                }

                try
                {
                    sentMessage = await SendArticleOrShortened(botClient, chatId, threadId, latestArticle);
                }
                catch (ApiRequestException exception) when (IsArticleRejection(exception))
                {
                    // Telegram rejected the article itself, sending it again would fail the same way.
                    // Recorded as failed, so it is skipped and the next article is still sent.
                    logger.LogWarning("Telegram rejected RSS article to ChatId: {ChatId}. Url: {Url}. Skipped. Reason: {Message}",
                        chatId, latestArticle.Link, exception.Message);

                    MarkAsFailed(history, exception);
                    await mongoDbContext.SaveChangesAsync();
                    continue;
                }
                catch (ApiRequestException)
                {
                    // Temporary or chat problem, so it has to be sent again on the next run
                    mongoDbContext.RssHistory.Remove(history);
                    await mongoDbContext.SaveChangesAsync();
                    throw;
                }
                catch (RequestException exception) when (IsTemporaryStatus(exception.HttpStatusCode))
                {
                    // Same as a temporary Telegram error, only the response had no Telegram error body
                    mongoDbContext.RssHistory.Remove(history);
                    await mongoDbContext.SaveChangesAsync();
                    throw;
                }
                catch (Exception exception) when (NeverReachedTelegram(exception))
                {
                    // The request never left this machine, so the article has to be sent again on the next run.
                    // Stop here, so the following articles do not get sent before this one.
                    logger.LogWarning("Could not reach Telegram to send RSS article to ChatId: {ChatId}. Url: {Url}. Retry on next run. Reason: {Message}",
                        chatId, latestArticle.Link, exception.InnerException?.Message ?? exception.Message);

                    mongoDbContext.RssHistory.Remove(history);
                    await mongoDbContext.SaveChangesAsync();
                    break;
                }
                catch (Exception exception)
                {
                    // Telegram may have received it, keep the history to not send it twice
                    logger.LogWarning(exception, "Unknown delivery of RSS article to ChatId: {ChatId}. Url: {Url}", chatId, latestArticle.Link);
                }
            }

            var rssSetting = await mongoDbContext.RssSetting
                .Where(x => x.ChatId == chatId)
                .WhereIf(threadId > 0, x => x.ThreadId == threadId)
                .Where(x => x.RssUrl == rssUrl)
                .FirstOrDefaultAsync();

            if (rssSetting != null && sentMessage.MessageId > 0)
            {
                rssSetting.LastSuccessDate = DateTime.UtcNow;
                await mongoDbContext.SaveChangesAsync();
            }
        }
        catch (Exception exception)
        {
            // Drop whatever failed to be saved, so it is not written along with the error below
            mongoDbContext.ChangeTracker.Clear();

            var exceptionMessage = exception.InnerException?.Message ?? exception.Message;

            if (exception.IsIgnorable())
            {
                logger.LogWarning("Error while sending RSS for ChatId: {ChatId}, Url: {Url}. Reason: {Message}", chatId, rssUrl, exception.Message);
                var findRssSetting = await mongoDbContext.RssSetting
                    .Where(entity => entity.ChatId == chatId)
                    .Where(entity => entity.RssUrl == rssUrl)
                    .Where(entity => entity.Status == EventStatus.Complete)
                    .ToListAsync();


                foreach (var rss in findRssSetting)
                {
                    rss.Status = EventStatus.InProgress;
                    rss.LastErrorMessage = exceptionMessage;
                    rss.TransactionId = trxId;
                    await mongoDbContext.SaveChangesAsync();

                    HangfireUtil.RemoveRecurringJob(rss.CronJobId);
                    logger.LogWarning("Removed RSS CronJob for ChatId: {ChatId}, Url: {Url}. Reason: {Message}", rss.ChatId, rss.RssUrl, exceptionMessage);
                }
            }
            else
            {
                logger.LogError(exception, "Error while sending RSS article to Chat: {ChatId}. Url: {Url}", chatId, rssUrl);
            }

            mongoDbContext.RssHistory.Add(new RssHistoryEntity {
                ChatId = chatId,
                ThreadId = threadId,
                RssUrl = rssUrl,
                Status = EventStatus.Complete,
                CreatedDate = DateTime.UtcNow,
                UpdatedDate = DateTime.UtcNow,
                Exception = exception.GetType().Name,
                ErrorMessage = exceptionMessage,
                HistoryType = HistoryType.Error,
                HistoryTypeName = nameof(HistoryType.Error),
                TransactionId = trxId
            });
        }

        await mongoDbContext.SaveChangesAsync();

        return true;
    }

    // Only for a feed which cannot be parsed, such as a releases page stored as the feed URL
    private async Task<string?> FindReadableFeed(string rssUrl)
    {
        if (!await rssUrl.IsUnparsableFeedAsync())
            return null;

        try
        {
            var detected = await rssUrl.DetectRss(throwIfError: true);
            return detected == rssUrl ? null : detected;
        }
        catch (Exception exception)
        {
            logger.LogWarning("No readable feed found for Url: {Url}. Reason: {Message}", rssUrl, exception.Message);
            return null;
        }
    }

    // OriginalRssUrl is kept as it was. History is matched by article link, so sent articles stay sent.
    private async Task ChangeFeedUrl(long chatId, int? threadId, string rssUrl, string newRssUrl)
    {
        var settings = await mongoDbContext.RssSetting
            .Where(entity => entity.ChatId == chatId)
            .Where(entity => entity.RssUrl == rssUrl)
            .Where(entity => entity.Status != EventStatus.Deleted)
            .ToListAsync();

        foreach (var setting in settings.Where(entity => (entity.ThreadId ?? 0) == (threadId ?? 0)))
        {
            setting.RssUrl = newRssUrl;
            await mongoDbContext.SaveChangesAsync();

            if (setting.Status != EventStatus.Complete || string.IsNullOrEmpty(setting.CronJobId))
                continue;

            await registerRssJobUrlUseCase.Handle(new RegisterRssJobUrlRequest {
                ChatId = chatId,
                ThreadId = setting.ThreadId,
                Url = newRssUrl,
                JobId = setting.CronJobId
            });
        }
    }

    // The unique index on _id makes the insert atomic, which also holds on a standalone MongoDB server
    private async Task<bool> TryClaimArticle(RssHistoryEntity history)
    {
        mongoDbContext.RssHistory.Add(history);

        try
        {
            await mongoDbContext.SaveChangesAsync();
            return true;
        }
        catch (Exception)
        {
            mongoDbContext.Entry(history).State = EntityState.Detached;

            // Any other failure than an already recorded article is an error
            if (!await mongoDbContext.RssHistory.AsNoTracking().AnyAsync(x => x.Id == history.Id))
                throw;

            return false;
        }
    }

    private static ObjectId ArticleClaimId(long chatId, int? threadId, string articleUrl)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{chatId}|{threadId ?? 0}|{articleUrl}"));

        return new ObjectId(hash[..12]);
    }

    // Only failures before the request is written prove non-delivery.
    // A timeout, a reset connection or an unreadable response is ambiguous, Telegram may have received the article.
    private static bool NeverReachedTelegram(Exception exception)
    {
        for (var current = exception; current != null; current = current.InnerException)
        {
            if (current is not HttpRequestException httpException)
                continue;

            return httpException.HttpRequestError switch {
                HttpRequestError.NameResolutionError => true,
                HttpRequestError.SecureConnectionError => true,
                HttpRequestError.ConnectionError => httpException.InnerException is SocketException {
                    SocketErrorCode: SocketError.ConnectionRefused or SocketError.HostNotFound or SocketError.TryAgain
                        or SocketError.HostUnreachable or SocketError.NetworkUnreachable
                },
                _ => false
            };
        }

        return false;
    }

    // 400 errors that come from the article content, the same article gets the same error every time
    private static readonly string[] ArticleProblems = [
        "can't parse entities",
        "message is too long",
        "message text is empty",
        "unsupported start tag",
        "can't find end tag",
        "unexpected end tag"
    ];

    private static bool IsArticleRejection(ApiRequestException exception) =>
        exception.ErrorCode == 400 && ArticleProblems.Any(problem => exception.Message.Contains(problem, StringComparison.OrdinalIgnoreCase));

    private static bool IsTooLong(ApiRequestException exception) =>
        exception.ErrorCode == 400 && exception.Message.Contains("message is too long", StringComparison.OrdinalIgnoreCase);

    private static bool IsTemporaryStatus(HttpStatusCode? statusCode) =>
        statusCode is HttpStatusCode.TooManyRequests || (int)(statusCode ?? 0) >= 500;

    // Status stays Complete, so GetLastRssArticle still finds the row and the article is not tried again
    private static void MarkAsFailed(RssHistoryEntity history, Exception exception)
    {
        history.HistoryType = HistoryType.Error;
        history.HistoryTypeName = nameof(HistoryType.Error);
        history.Exception = exception.GetType().Name;
        history.ErrorMessage = exception.Message;
        history.UpdatedDate = DateTime.UtcNow;
    }

    private async Task<Message> SendArticleOrShortened(ITelegramBotClient botClient, long chatId, int? threadId, ReadRssItem article)
    {
        try
        {
            return await SendArticle(botClient, chatId, threadId, article.Content);
        }
        catch (ApiRequestException exception) when (IsTooLong(exception))
        {
            // Too long for Telegram, so only the title and link are sent, the same way the article is linked in the full message
            logger.LogWarning("RSS article is too long for ChatId: {ChatId}. Url: {Url}. Sending title and link only", chatId, article.Link);

            var shortContent = HtmlMessage.Empty.Url(article.Link, (article.Title ?? article.Link).Trim()).ToString();
            return await SendArticle(botClient, chatId, threadId, shortContent);
        }
    }

    private async Task<Message> SendArticle(ITelegramBotClient botClient, long chatId, int? threadId, string content)
    {
        try
        {
            return await botClient.SendMessage(
                chatId: chatId,
                messageThreadId: threadId,
                text: content,
                parseMode: ParseMode.Html,
                linkPreviewOptions: true
            );
        }
        catch (ApiRequestException exception) when (exception.Message.Contains("thread not found"))
        {
            logger.LogWarning(exception, "Trying send RSS without thread to ChatId: {ChatId}", chatId);
            return await botClient.SendMessage(
                chatId: chatId,
                text: content,
                parseMode: ParseMode.Html,
                linkPreviewOptions: true
            );
        }
    }
}
