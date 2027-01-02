using FluentValidation;
using Microsoft.Extensions.Logging;
using ZiziBot.Application.Common.Dtos;

namespace ZiziBot.Application.Features.UseCases.Mirror;

public struct DonationSettlementRequest
{
    public string OrderId { get; set; }
}

public class DonationSettlementValidator : AbstractValidator<DonationSettlementRequest>
{
    public DonationSettlementValidator()
    {
        RuleFor(x => x.OrderId).NotEmpty();
    }
}

public class DonationSettlementResponse
{
    public ParseMethod Method { get; set; }
    public bool IsValid { get; set; }
    public bool IsProviderFailed { get; set; }
    public DonationSource Source { get; set; }
    public string? OrderId { get; set; }
    public string PaymentUrl { get; set; }
    public DateTime OrderDate { get; set; }
    public string? PaymentMethod { get; set; }
    public int CendolCount { get; set; }
    public string? Cendols { get; set; }
    public int AdminFees { get; set; }
    public int Subtotal { get; set; }
    public string? RawText { get; set; }
}

public class DonationSettlementUseCase(
    ILogger<DonationSettlementUseCase> logger,
    DonationSettlementValidator validator,
    MirrorPaymentRestService mirrorPaymentRestService
)
{
    private static readonly TimeSpan ApiTimeout = TimeSpan.FromSeconds(30);

    public async Task<DonationSettlementResponse> Handle(DonationSettlementRequest request)
    {
        logger.LogInformation("Reading information for OrderId: {OrderId}", request.OrderId);

        // Sequential on purpose: a "not found" from one provider is much faster than a valid answer from the other.
        var trakteerDonation = await GetDonationFromApi(mirrorPaymentRestService.GetTrakteerApi, request.OrderId);
        var saweriaDonation = trakteerDonation is { IsValid: true }
            ? null
            : await GetDonationFromApi(mirrorPaymentRestService.GetSaweriaApi, request.OrderId);

        var parsedDonationDto = trakteerDonation is { IsValid: true } ? trakteerDonation : saweriaDonation;

        if (parsedDonationDto is not { IsValid: true })
        {
            var isProviderFailed = trakteerDonation == null || saweriaDonation == null;
            logger.LogWarning("No valid donation for OrderId: {OrderId}. Provider failed: {IsProviderFailed}", request.OrderId, isProviderFailed);

            return new DonationSettlementResponse() { IsProviderFailed = isProviderFailed };
        }

        logger.LogDebug("OrderId: {OrderId} from Source: {Source} is Valid: {IsValid}", request.OrderId, parsedDonationDto.Source, parsedDonationDto.IsValid);

        var donationSettlement = new DonationSettlementResponse()
        {
            Method = parsedDonationDto.Method,
            IsValid = parsedDonationDto.IsValid,
            Source = parsedDonationDto.Source,
            OrderId = parsedDonationDto.OrderId,
            PaymentUrl = parsedDonationDto.PaymentUrl,
            OrderDate = parsedDonationDto.OrderDate,
            PaymentMethod = parsedDonationDto.PaymentMethod,
            CendolCount = parsedDonationDto.CendolCount,
            Cendols = parsedDonationDto.Cendols,
            Subtotal = parsedDonationDto.Subtotal,
            AdminFees = parsedDonationDto.AdminFees,
            RawText = parsedDonationDto.RawText
        };

        return donationSettlement;
    }

    /// <returns>The provider answer, or null when the provider API could not be reached.</returns>
    private async Task<ParsedDonationDto?> GetDonationFromApi(Func<string, CancellationToken, Task<ParsedDonationDto>> getDonation, string orderId)
    {
        using var cts = new CancellationTokenSource(ApiTimeout);

        try
        {
            return await getDonation(orderId, cts.Token);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Donation API failed for OrderId: {OrderId}", orderId);
            return null;
        }
    }
}