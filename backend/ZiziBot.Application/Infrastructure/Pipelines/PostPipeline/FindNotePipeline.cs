using Microsoft.Extensions.Logging;
using ZiziBot.Application.Common.Dtos;

namespace ZiziBot.Application.Infrastructure.Pipelines.PostPipeline;

public class FindNotePipeline<TRequest, TResponse>(
    ILogger<FindNotePipeline<TRequest, TResponse>> logger,
    DataFacade dataFacade,
    ServiceFacade serviceFacade
) : ITelegramPostProcessPipeline<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    public async Task ProcessAsync(TRequest request, TResponse response, CancellationToken cancellationToken)
    {
        if (request is not BotRequestBase botRequest)
            return;

        if (botRequest.Source != ResponseSource.Bot ||
            botRequest.ChatId == 0)
            return;

        botRequest.ReplyMessage = true;
        botRequest.CleanupTargets = new[] {
            CleanupTarget.None
        };

        serviceFacade.TelegramService.SetupResponse(botRequest);

        var listNote = await dataFacade.ChatSetting.GetAllByChat(botRequest.ChatIdentifier);

        if (listNote.Count == 0)
        {
            logger.LogDebug("No note found in ChatId: {ChatId}", botRequest.ChatIdentifier);
            return;
        }

        var words = botRequest.MessageTexts?.Where(x => x.StartsWith('#')).ToList();

        if (words?.Count > 0)
        {
            //find note single word - invoked by hashtag (#)
            foreach (var note in words
                         .Select(word => word.Replace("#", ""))
                         .Select(tag => listNote.FirstOrDefault(x => x.Query == tag)))
                await SendNoteAsync(note);
        }
        else
        {
            //find note by text - invoked by entire message text
            await SendNoteAsync(listNote.FirstOrDefault(x =>
                botRequest.MessageText?.Equals(x.Query, StringComparison.CurrentCultureIgnoreCase) ?? false));
        }

        async Task SendNoteAsync(NoteDto? note)
        {
            if (note == null)
                return;

            var dataType = (CommonMediaType)note.DataType;

            logger.LogInformation("Sending note {NoteId} with data type {DataType}", note.Id, dataType);

            var replyMarkup = note.RawButton.ToButtonMarkup();

            if (dataType <= CommonMediaType.Text)
                await serviceFacade.TelegramService.SendMessageText(note.Text, replyMarkup);
            else
                await serviceFacade.TelegramService.SendMediaAsync(
                    note.FileId,
                    caption: note.Text,
                    mediaType: dataType,
                    replyMarkup: replyMarkup
                );
        }
    }
}
