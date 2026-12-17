using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Models;

namespace TaiNgheVN.Core.Interfaces;

/// <summary>
/// MoMo Payment Gateway v2 service contract (Sandbox / Production via configuration).
/// </summary>
public interface IMoMoPaymentService
{
    /// <summary>
    /// Calls MoMo v2 create payment API and returns PayUrl + gateway metadata.
    /// </summary>
    Task<MoMoCreatePaymentResult> CreatePaymentAsync(
        Order order,
        string redirectUrl,
        string ipnUrl,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Queries MoMo v2 transaction status directly from server (/v2/gateway/api/query).
    /// Useful when IPN cannot reach localhost or user closed MoMo tab before redirect.
    /// </summary>
    Task<MoMoQueryPaymentResult> QueryPaymentAsync(
        string momoOrderId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Verifies MoMo v2 IPN / Redirect callback HMAC-SHA256 signature and partnerCode.
    /// </summary>
    bool VerifyCallbackSignature(MoMoCallbackPayload payload);

    /// <summary>
    /// Extracts the internal numeric Order.Id from a MoMo orderId (format: TNV_{id}_{timestamp}).
    /// </summary>
    bool TryParseOrderId(string? momoOrderId, out int orderId);
}
