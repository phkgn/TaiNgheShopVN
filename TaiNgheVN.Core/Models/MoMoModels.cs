namespace TaiNgheVN.Core.Models;

public sealed class MoMoCreatePaymentResult
{
    public bool IsSuccess { get; init; }
    public string PayUrl { get; init; } = string.Empty;
    public string QrCodeUrl { get; init; } = string.Empty;
    public string DeepLink { get; init; } = string.Empty;
    public string MoMoOrderId { get; init; } = string.Empty;
    public string RequestId { get; init; } = string.Empty;
    public int ResultCode { get; init; }
    public string Message { get; init; } = string.Empty;

    public static MoMoCreatePaymentResult Success(
        string payUrl,
        string momoOrderId,
        string requestId,
        string qrCodeUrl = "",
        string deepLink = "",
        string message = "Tạo giao dịch MoMo thành công.") => new()
    {
        IsSuccess = true,
        PayUrl = payUrl,
        QrCodeUrl = qrCodeUrl,
        DeepLink = deepLink,
        MoMoOrderId = momoOrderId,
        RequestId = requestId,
        ResultCode = 0,
        Message = message
    };

    public static MoMoCreatePaymentResult Failure(string message, int resultCode = -1) => new()
    {
        IsSuccess = false,
        ResultCode = resultCode,
        Message = message
    };
}

/// <summary>
/// Shared payload model for both MoMo v2 IPN (POST JSON) and Redirect Return (GET query).
/// </summary>
public sealed class MoMoCallbackPayload
{
    public string PartnerCode { get; set; } = string.Empty;
    public string OrderId { get; set; } = string.Empty;
    public string RequestId { get; set; } = string.Empty;
    public long Amount { get; set; }
    public string OrderInfo { get; set; } = string.Empty;
    public string OrderType { get; set; } = string.Empty;
    public long TransId { get; set; }
    public int ResultCode { get; set; }
    public string Message { get; set; } = string.Empty;
    public string PayType { get; set; } = string.Empty;
    public long ResponseTime { get; set; }
    public string ExtraData { get; set; } = string.Empty;
    public string Signature { get; set; } = string.Empty;
}

/// <summary>
/// Result of MoMo v2 Query Transaction Status API (/v2/gateway/api/query).
/// </summary>
public sealed class MoMoQueryPaymentResult
{
    public bool IsQuerySuccess { get; init; }
    public bool IsPaid => IsQuerySuccess && ResultCode == 0;
    public int ResultCode { get; init; } = -1;
    public long Amount { get; init; }
    public long TransId { get; init; }
    public string Message { get; init; } = string.Empty;

    public static MoMoQueryPaymentResult FromResponse(int resultCode, long amount, long transId, string message) => new()
    {
        IsQuerySuccess = true,
        ResultCode = resultCode,
        Amount = amount,
        TransId = transId,
        Message = message
    };

    public static MoMoQueryPaymentResult Failure(string message, int resultCode = -1) => new()
    {
        IsQuerySuccess = false,
        ResultCode = resultCode,
        Message = message
    };
}
