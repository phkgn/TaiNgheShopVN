using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Models;
using TaiNgheVN.Infrastructure.Services;
using Xunit;

namespace TaiNgheVN.Tests;

public class MoMoPaymentServiceTests
{
    private static MoMoOptions CreateValidOptions() => new()
    {
        Endpoint = "https://test-payment.momo.vn/v2/gateway/api/create",
        PartnerCode = "MOMO_TEST",
        AccessKey = "TEST_ACCESS_KEY",
        SecretKey = "TEST_SECRET_KEY_1234567890",
        RequestType = "payWithMethod",
        Language = "vi"
    };

    private static MoMoPaymentService CreateService(HttpMessageHandler handler, MoMoOptions? options = null)
    {
        var http = new HttpClient(handler);
        return new MoMoPaymentService(
            http,
            Options.Create(options ?? CreateValidOptions()),
            NullLogger<MoMoPaymentService>.Instance);
    }

    [Fact]
    public async Task CreatePaymentAsync_ValidOrder_SignsAndReturnsPayUrl()
    {
        string? capturedBody = null;
        var handler = new StubHttpMessageHandler(async req =>
        {
            capturedBody = await req.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"resultCode":0,"message":"Successful.","payUrl":"https://test-payment.momo.vn/v2/gateway/pay?t=abc","qrCodeUrl":"momo://qr","deeplink":"momo://app"}""",
                    Encoding.UTF8,
                    "application/json")
            };
        });

        var options = CreateValidOptions();
        var svc = CreateService(handler, options);
        var order = new Order { Id = 42, DiscountedTotal = 2_500_000, PaymentMethod = PaymentMethod.MoMo };

        var result = await svc.CreatePaymentAsync(order, "https://shop.local/Checkout/MoMoReturn", "https://shop.local/Checkout/MoMoIpn");

        Assert.True(result.IsSuccess);
        Assert.Equal("https://test-payment.momo.vn/v2/gateway/pay?t=abc", result.PayUrl);
        Assert.StartsWith("TNV_42_", result.MoMoOrderId);
        Assert.NotNull(capturedBody);

        using var doc = JsonDocument.Parse(capturedBody!);
        var root = doc.RootElement;
        var expectedRaw = MoMoPaymentService.BuildCreateRawSignature(
            options.AccessKey,
            order.DiscountedTotal,
            "",
            "https://shop.local/Checkout/MoMoIpn",
            root.GetProperty("orderId").GetString()!,
            root.GetProperty("orderInfo").GetString()!,
            options.PartnerCode,
            "https://shop.local/Checkout/MoMoReturn",
            root.GetProperty("requestId").GetString()!,
            options.RequestType);
        var expectedSig = MoMoPaymentService.ComputeHmacSha256Hex(expectedRaw, options.SecretKey);
        Assert.Equal(expectedSig, root.GetProperty("signature").GetString());
    }

    [Fact]
    public async Task CreatePaymentAsync_MissingConfig_ReturnsFailureWithoutCallingHttp()
    {
        var called = false;
        var handler = new StubHttpMessageHandler(_ =>
        {
            called = true;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        var svc = CreateService(handler, new MoMoOptions { PartnerCode = "", AccessKey = "", SecretKey = "" });
        var result = await svc.CreatePaymentAsync(new Order { Id = 1, DiscountedTotal = 100_000 }, "https://a/r", "https://a/i");

        Assert.False(result.IsSuccess);
        Assert.False(called);
        Assert.Contains("chưa được cấu hình", result.Message);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(500)]
    [InlineData(50_000_001)]
    public async Task CreatePaymentAsync_OutOfRangeAmount_ReturnsFailure(long amount)
    {
        var handler = new StubHttpMessageHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        var svc = CreateService(handler);

        var result = await svc.CreatePaymentAsync(new Order { Id = 1, DiscountedTotal = amount }, "https://a/r", "https://a/i");

        Assert.False(result.IsSuccess);
        Assert.Contains("Số tiền", result.Message);
    }

    [Fact]
    public async Task CreatePaymentAsync_MoMoErrorResultCode_ReturnsFailureWithCode()
    {
        var handler = new StubHttpMessageHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"resultCode":5,"message":"Invalid signature"}""", Encoding.UTF8, "application/json")
        }));
        var svc = CreateService(handler);

        var result = await svc.CreatePaymentAsync(new Order { Id = 7, DiscountedTotal = 250_000 }, "https://a/r", "https://a/i");

        Assert.False(result.IsSuccess);
        Assert.Equal(5, result.ResultCode);
        Assert.Contains("Invalid signature", result.Message);
    }

    [Fact]
    public async Task CreatePaymentAsync_NetworkError_ReturnsActionableFailure()
    {
        var handler = new StubHttpMessageHandler(_ => throw new HttpRequestException("Connection refused"));
        var svc = CreateService(handler);

        var result = await svc.CreatePaymentAsync(new Order { Id = 7, DiscountedTotal = 250_000 }, "https://a/r", "https://a/i");

        Assert.False(result.IsSuccess);
        Assert.Contains("Không thể kết nối", result.Message);
    }

    [Fact]
    public void VerifyCallbackSignature_ValidAndTamperedPayloads_HandledCorrectly()
    {
        var options = CreateValidOptions();
        var svc = CreateService(new StubHttpMessageHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))), options);

        var payload = new MoMoCallbackPayload
        {
            PartnerCode = options.PartnerCode,
            OrderId = "TNV_42_1734400000000",
            RequestId = "TNV_42_1734400000000_abcd1234",
            Amount = 2_500_000,
            OrderInfo = "Thanh toan don hang #42 - TaiNgheVN",
            OrderType = "momo_wallet",
            TransId = 4123456789,
            ResultCode = 0,
            Message = "Successful.",
            PayType = "qr",
            ResponseTime = 1734400010000,
            ExtraData = ""
        };

        var raw = MoMoPaymentService.BuildCallbackRawSignature(
            options.AccessKey, payload.Amount, payload.ExtraData, payload.Message,
            payload.OrderId, payload.OrderInfo, payload.OrderType, payload.PartnerCode,
            payload.PayType, payload.RequestId, payload.ResponseTime, payload.ResultCode, payload.TransId);
        payload.Signature = MoMoPaymentService.ComputeHmacSha256Hex(raw, options.SecretKey);

        Assert.True(svc.VerifyCallbackSignature(payload));

        // Tamper amount
        payload.Amount = 1_000;
        Assert.False(svc.VerifyCallbackSignature(payload));

        // Restore amount, tamper partnerCode
        payload.Amount = 2_500_000;
        payload.PartnerCode = "OTHER";
        Assert.False(svc.VerifyCallbackSignature(payload));
    }

    [Theory]
    [InlineData("TNV_42_1734400000000", true, 42)]
    [InlineData("TNV_1_999", true, 1)]
    [InlineData("TNV_0_1734400000000", false, 0)]
    [InlineData("TNV_-5_1734400000000", false, 0)]
    [InlineData("OTHER_42_1734400000000", false, 0)]
    [InlineData("TNV_42_abc", false, 0)]
    [InlineData("TNV_42", false, 0)]
    [InlineData("", false, 0)]
    [InlineData(null, false, 0)]
    public void TryParseOrderId_ValidatesStrictFormat(string? momoOrderId, bool expectedOk, int expectedId)
    {
        var svc = CreateService(new StubHttpMessageHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))));
        var ok = svc.TryParseOrderId(momoOrderId, out var id);

        Assert.Equal(expectedOk, ok);
        Assert.Equal(expectedId, id);
    }

    [Fact]
    public void PaymentMethodHelper_ReturnsConsistentLabelsForAllMethods()
    {
        Assert.Equal("COD", PaymentMethodHelper.GetShortName(PaymentMethod.COD));
        Assert.Equal("Chuyển khoản", PaymentMethodHelper.GetShortName(PaymentMethod.BankTransfer));
        Assert.Equal("MoMo", PaymentMethodHelper.GetShortName(PaymentMethod.MoMo));
        Assert.Equal("MoMo", PaymentMethodHelper.GetShortName("MoMo"));
        Assert.Contains("MoMo", PaymentMethodHelper.GetDisplayName(PaymentMethod.MoMo));
    }

    [Fact]
    public async Task QueryPaymentAsync_PaidTransaction_SignsAndReturnsIsPaid()
    {
        string? capturedUrl = null;
        string? capturedBody = null;
        var handler = new StubHttpMessageHandler(async req =>
        {
            capturedUrl = req.RequestUri?.ToString();
            capturedBody = await req.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"resultCode":0,"message":"Thành công.","amount":2500000,"transId":4123456789}""",
                    Encoding.UTF8,
                    "application/json")
            };
        });

        var options = CreateValidOptions();
        var svc = CreateService(handler, options);
        var result = await svc.QueryPaymentAsync("TNV_42_1734000000000");

        Assert.True(result.IsQuerySuccess);
        Assert.True(result.IsPaid);
        Assert.Equal(2_500_000, result.Amount);
        Assert.Equal(4123456789, result.TransId);
        Assert.Equal("https://test-payment.momo.vn/v2/gateway/api/query", capturedUrl);

        using var doc = JsonDocument.Parse(capturedBody!);
        var root = doc.RootElement;
        var expectedRaw = MoMoPaymentService.BuildQueryRawSignature(
            options.AccessKey,
            "TNV_42_1734000000000",
            options.PartnerCode,
            root.GetProperty("requestId").GetString()!);
        Assert.Equal(
            MoMoPaymentService.ComputeHmacSha256Hex(expectedRaw, options.SecretKey),
            root.GetProperty("signature").GetString());
    }

    [Fact]
    public async Task QueryPaymentAsync_PendingResultCode1000_ReturnsNotPaid()
    {
        var handler = new StubHttpMessageHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"resultCode":1000,"message":"Giao dịch đang chờ người dùng xác nhận.","amount":2500000,"transId":0}""",
                Encoding.UTF8,
                "application/json")
        }));

        var svc = CreateService(handler);
        var result = await svc.QueryPaymentAsync("TNV_42_1734000000000");

        Assert.True(result.IsQuerySuccess);
        Assert.False(result.IsPaid);
        Assert.Equal(1000, result.ResultCode);
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> _responder;

        public StubHttpMessageHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder)
            => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => _responder(request);
    }
}
