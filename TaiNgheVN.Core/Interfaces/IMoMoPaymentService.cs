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
    /// Creates a MoMo payment using a caller-supplied, persisted providerOrderId/requestId so the
    /// transaction record can be reserved before calling the gateway and remains the stable
    /// reference for callbacks/queries. Implementations that only support the legacy overload
    /// fall back to it (keeping test doubles/legacy providers compatible).
    /// </summary>
    async Task<MoMoCreatePaymentResult> CreatePaymentAsync(
        Order order,
        string redirectUrl,
        string ipnUrl,
        string providerOrderId,
        string requestId,
        CancellationToken cancellationToken = default)
        => await CreatePaymentAsync(order, redirectUrl, ipnUrl, cancellationToken);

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
