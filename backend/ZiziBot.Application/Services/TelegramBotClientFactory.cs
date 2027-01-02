using Telegram.Bot;

namespace ZiziBot.Application.Services;

public class TelegramBotClientFactory
{
    public virtual ITelegramBotClient Create(string token) => new TelegramBotClient(token);
}
