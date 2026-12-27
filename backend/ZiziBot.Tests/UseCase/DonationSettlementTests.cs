using Xunit;
using ZiziBot.Application.Features.UseCases.Mirror;
using ZiziBot.Application.Common.Enums;

namespace ZiziBot.Tests.UseCase;

public class DonationSettlementTests(DonationSettlementUseCase donationSettlementUseCase)
{
    [Theory]
    [InlineData("39dfd172-bd31-5141-9e65-c63c58ccee1b")]
    public async Task DonationSettlementTest(string orderId)
    {
        var donationSettlementResponse = await donationSettlementUseCase.Handle(new DonationSettlementRequest() {
            OrderId = orderId
        });

        donationSettlementResponse.ShouldBeOfType<DonationSettlementResponse>();
        donationSettlementResponse.OrderId.ShouldNotBeNullOrWhiteSpace();
        donationSettlementResponse.OrderId.ShouldBe(orderId);
        donationSettlementResponse.CendolCount.ShouldBeGreaterThan(0);
        donationSettlementResponse.Subtotal.ShouldBeGreaterThan(0);
        donationSettlementResponse.Source.ShouldNotBe(DonationSource.Unknown);
    }

    // The tests below use fake provider responses, so they never reach Trakteer or Saweria.

    private const string FakeOrderId = "4c50ed86-fe83-5dc7-940b-ca50cf36d4da";
    private const string TrakteerNotFound = """{"error":"Payload not found"}""";
    private const string SaweriaNotFound = """{"IsValid":false,"Message":"Transaksi tidak ditemukan atau belum selesai"}""";
    private const string SaweriaDonation = $$"""{"OrderId":"{{FakeOrderId}}","OrderDate":"2026-12-16T11:35:47Z","Total":10000}""";

    [Fact]
    public async Task Trakteer_UsesCendolCountFromApi()
    {
        using var httpTest = FakeProviders(TrakteerDonation("success"), SaweriaNotFound);

        var result = await SettleFakeOrder();

        result.IsValid.ShouldBeTrue();
        result.OrderId.ShouldBe(FakeOrderId);
        result.Source.ShouldBe(DonationSource.Trakteer);
        result.CendolCount.ShouldBe(6); // 38097 / 5000 would give 7
        result.Subtotal.ShouldBe(38097);
        result.AdminFees.ShouldBe(297);
        // The API labels Jakarta time as "Z", the payment expiry check relies on this wall clock value
        result.OrderDate.ToString("yyyy-MM-dd HH:mm:ss").ShouldBe("2026-12-16 11:35:47");
    }

    [Theory]
    [InlineData(TrakteerNotFound, 200)]
    [InlineData("oops", 500)]
    public async Task Saweria_IsUsedWhenTrakteerHasNoAnswer(string trakteerBody, int trakteerStatus)
    {
        using var httpTest = FakeProviders(trakteerBody, SaweriaDonation, trakteerStatus);

        var result = await SettleFakeOrder();

        result.IsValid.ShouldBeTrue();
        result.IsProviderFailed.ShouldBeFalse();
        result.Source.ShouldBe(DonationSource.Saweria);
        result.CendolCount.ShouldBe(2);
    }

    [Theory]
    [InlineData(TrakteerNotFound, 200, false)]
    [InlineData("oops", 500, true)]
    public async Task NoValidDonation_IsNotSettled(string trakteerBody, int trakteerStatus, bool isProviderFailed)
    {
        using var httpTest = FakeProviders(trakteerBody, SaweriaNotFound, trakteerStatus);

        var result = await SettleFakeOrder();

        result.IsValid.ShouldBeFalse();
        result.IsProviderFailed.ShouldBe(isProviderFailed);
        result.OrderId.ShouldBeNull();
    }

    [Fact]
    public async Task UnpaidTrakteerOrder_IsNotSettled()
    {
        using var httpTest = FakeProviders(TrakteerDonation("pending"), SaweriaNotFound);

        var result = await SettleFakeOrder();

        result.IsValid.ShouldBeFalse();
        result.OrderId.ShouldBeNull();
    }

    private static string TrakteerDonation(string status) =>
        $$"""{"OrderId":"{{FakeOrderId}}","Status":"{{status}}","OrderDate":"2026-12-16T11:35:47Z","PaymentMethod":"QRIS","CendolCount":6,"AdminFees":297,"Total":38097,"UnitPrice":6000,"UnitName":"Cendol"}""";

    private static Flurl.Http.Testing.HttpTest FakeProviders(string trakteerBody, string saweriaBody, int trakteerStatus = 200)
    {
        var httpTest = new Flurl.Http.Testing.HttpTest();
        httpTest.ForCallsTo("*").WithQueryParam("url").RespondWith(trakteerBody, trakteerStatus);
        httpTest.ForCallsTo("*").WithQueryParam("oid").RespondWith(saweriaBody);

        return httpTest;
    }

    private Task<DonationSettlementResponse> SettleFakeOrder() =>
        donationSettlementUseCase.Handle(new DonationSettlementRequest() { OrderId = FakeOrderId });
}
