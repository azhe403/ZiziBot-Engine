using Microsoft.EntityFrameworkCore;
using Serilog;

namespace ZiziBot.Application.Features.UseCases.Chat;

public class ChatActivityCleanerUseCase(DataFacade dataFacade)
{
    public async Task Handle()
    {
        var oldActivity = await dataFacade.MongoDb.ChatActivity
            .Where(x => x.CreatedDate <= DateTime.UtcNow.AddMonths(-2))
            .ToListAsync();

        if (oldActivity.Count != 0)
        {
            Log.Information("Delete Chat Activity Count: {Count} in 2 months", oldActivity.Count);
            dataFacade.MongoDb.ChatActivity.RemoveRange(oldActivity);
        }

        await dataFacade.MongoDb.SaveChangesAsync();
    }
}
