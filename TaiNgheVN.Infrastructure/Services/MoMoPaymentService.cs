using System.Globalization;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Core.Models;

namespace TaiNgheVN.Infrastructure.Services;

/// <summary>
/// MoMo Payment Gateway v2 integration (Sandbox / Production via MoMoOptions).
/// </summary>
public sealed class MoMoPaymentService : IMoMoPaymentService
{
    private const string OrderIdPrefix = "TNV_";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly MoMoOptions _options;
    private readonly ILogger<MoMoPaymentService> _logger;

    public MoMoPaymentService(
        HttpClient httpClient,
        IOptions<MoMoOptions> options,
        ILogger<MoMoPaymentService> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;
    }

    public Task<MoMoCreatePaymentResult> CreatePaymentAsync(
        Order order,
        string redirectUrl,
        string ipnUrl,
        CancellationToken cancellationToken = default)
    {
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var momoOrderId = $"{OrderIdPrefix}{order?.Id ?? 0}_{timestamp}";
        var requestId = $"{momoOrderId}_{Guid.NewGuid().ToString("N")[..8]}";
        return CreatePaymentCoreAsync(order, redirectUrl, ipnUrl, momoOrderId, requestId, cancellationToken);
    }

    public Task<MoMoCreatePaymentResult> CreatePaymentAsync(
        Order order,
        string redirectUrl,
        string ipnUrl,
        string providerOrderId,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var momoOrderId = string.IsNullOrWhiteSpace(providerOrderId)
            ? $"{OrderIdPrefix}{order?.Id ?? 0}_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}"
            : providerOrderId.Trim();
        var reqId = string.IsNullOrWhiteSpace(requestId)
            ? $"{momoOrderId}_{Guid.NewGuid().ToString("N")[..8]}"
            : requestId.Trim();
        return CreatePaymentCoreAsync(order, redirectUrl, ipnUrl, momoOrderId, reqId, cancellationToken);
    }

    private async Task<MoMoCreatePaymentResult> CreatePaymentCoreAsync(
        Order? order,
        string redirectUrl,
        string ipnUrl,
        string momoOrderId,
        string requestId,
        CancellationToken cancellationToken)
    {
        if (order is null)
            return MoMoCreatePaymentResult.Failure("Đơn hàng không hợp lệ.");

        if (!_options.IsConfigured)
            return MoMoCreatePaymentResult.Failure("Cổng thanh toán MoMo chưa được cấu hình (thiếu PartnerCode/AccessKey/SecretKey/Endpoint).");

        if (string.IsNullOrWhiteSpace(redirectUrl) || string.IsNullOrWhiteSpace(ipnUrl))
            return MoMoCreatePaymentResult.Failure("Thiếu URL callback cho giao dịch MoMo.");

        var amount = order.DiscountedTotal;
        if (amount < _options.MinAmount || amount > _options.MaxAmount)
        {
            return MoMoCreatePaymentResult.Failure(
                $"Số tiền thanh toán MoMo phải từ {_options.MinAmount:N0} ₫ đến {_options.MaxAmount:N0} ₫.");
        }

        var orderInfo = $"Thanh toan don hang #{order.Id} - TaiNgheVN";
        var extraData = string.Empty;
        var requestType = string.IsNullOrWhiteSpace(_options.RequestType) ? "payWithMethod" : _options.RequestType.Trim();
        var lang = string.IsNullOrWhiteSpace(_options.Language) ? "vi" : _options.Language.Trim();

        var rawSignature = BuildCreateRawSignature(
            _options.AccessKey,
            amount,
            extraData,
            ipnUrl,
            momoOrderId,
            orderInfo,
            _options.PartnerCode,
            redirectUrl,
            requestId,
            requestType);

        var signature = ComputeHmacSha256Hex(rawSignature, _options.SecretKey);

        var payload = new MoMoCreateRequest
        {
            PartnerCode = _options.PartnerCode,
            PartnerName = "TaiNgheVN",
            StoreId = "TaiNgheVN-Web",
            RequestId = requestId,
            Amount = amount,
            OrderId = momoOrderId,
            OrderInfo = orderInfo,
            RedirectUrl = redirectUrl,
            IpnUrl = ipnUrl,
            Lang = lang,
            ExtraData = extraData,
            RequestType = requestType,
            AutoCapture = true,
            Signature = signature
        };

        try
        {
            using var response = await _httpClient.PostAsJsonAsync(_options.Endpoint, payload, JsonOptions, cancellationToken);
            var rawBody = response.Content is null
                ? string.Empty
                : await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "MoMo create API returned HTTP {StatusCode} for order #{OrderId}: {Body}",
                    (int)response.StatusCode, order.Id, SanitizeBodyForLog(rawBody));
                return MoMoCreatePaymentResult.Failure(
                    $"Phản hồi từ cổng MoMo không hợp lệ (HTTP {(int)response.StatusCode}).");
            }

            MoMoCreateResponse? momoResponse;
            try
            {
                momoResponse = JsonSerializer.Deserialize<MoMoCreateResponse>(rawBody, JsonOptions);
            }
            catch (JsonException ex)
            {
                _logger.LogError(ex,
                    "MoMo create API returned non-JSON response (HTTP {StatusCode}) for order #{OrderId}: {Body}",
                    (int)response.StatusCode, order.Id, SanitizeBodyForLog(rawBody));
                return MoMoCreatePaymentResult.Failure("Phản hồi từ cổng MoMo không hợp lệ.");
            }

            if (momoResponse is null)
                return MoMoCreatePaymentResult.Failure("Không nhận được phản hồi từ cổng MoMo.");

            if (momoResponse.ResultCode is not int createResultCode)
            {
                _logger.LogWarning(
                    "MoMo create response missing resultCode (HTTP {StatusCode}) for order #{OrderId}: {Body}",
                    (int)response.StatusCode, order.Id, SanitizeBodyForLog(rawBody));
                return MoMoCreatePaymentResult.Failure("Phản hồi từ cổng MoMo không hợp lệ (thiếu resultCode).");
            }

            if (createResultCode != 0 || string.IsNullOrWhiteSpace(momoResponse.PayUrl))
            {
                _logger.LogWarning(
                    "MoMo create payment rejected for order #{OrderId}: resultCode={ResultCode}, message={Message}",
                    order.Id, createResultCode, momoResponse.Message);
                return MoMoCreatePaymentResult.Failure(
                    string.IsNullOrWhiteSpace(momoResponse.Message)
                        ? $"MoMo từ chối tạo giao dịch (mã {createResultCode})."
                        : $"MoMo: {momoResponse.Message} (mã {createResultCode}).",
                    createResultCode);
            }

            return MoMoCreatePaymentResult.Success(
                momoResponse.PayUrl,
                momoOrderId,
                requestId,
                momoResponse.QrCodeUrl ?? string.Empty,
                momoResponse.Deeplink ?? string.Empty,
                momoResponse.Message ?? "Tạo giao dịch MoMo thành công.");
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "MoMo create API timed out for order #{OrderId}", order.Id);
            return MoMoCreatePaymentResult.Failure("Kết nối tới cổng MoMo quá thời gian chờ. Vui lòng thử lại.");
        }
        catch (OperationCanceledException ex)
        {
            _logger.LogWarning(ex, "MoMo create API canceled for order #{OrderId}", order.Id);
            return MoMoCreatePaymentResult.Failure("Yêu cầu tạo giao dịch MoMo đã bị hủy. Vui lòng thử lại.");
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(ex, "MoMo create API network error for order #{OrderId}", order.Id);
            return MoMoCreatePaymentResult.Failure("Không thể kết nối tới cổng thanh toán MoMo. Vui lòng thử lại sau.");
        }
    }

    public async Task<MoMoQueryPaymentResult> QueryPaymentAsync(
        string momoOrderId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(momoOrderId))
            return MoMoQueryPaymentResult.Failure("Thiếu mã giao dịch MoMo.");

        if (!_options.IsConfigured)
            return MoMoQueryPaymentResult.Failure("Cổng thanh toán MoMo chưa được cấu hình.");

        var queryEndpoint = ResolveQueryEndpoint();
        var requestId = $"Q_{momoOrderId}_{Guid.NewGuid().ToString("N")[..8]}";
        var lang = string.IsNullOrWhiteSpace(_options.Language) ? "vi" : _options.Language.Trim();
        var rawSignature = BuildQueryRawSignature(_options.AccessKey, momoOrderId, _options.PartnerCode, requestId);
        var signature = ComputeHmacSha256Hex(rawSignature, _options.SecretKey);

        var payload = new MoMoQueryRequest
        {
            PartnerCode = _options.PartnerCode,
            RequestId = requestId,
            OrderId = momoOrderId,
            Lang = lang,
            Signature = signature
        };

        try
        {
            using var response = await _httpClient.PostAsJsonAsync(queryEndpoint, payload, JsonOptions, cancellationToken);
            var rawBody = response.Content is null
                ? string.Empty
                : await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "MoMo query API returned HTTP {StatusCode} for {MoMoOrderId}: {Body}",
                    (int)response.StatusCode, momoOrderId, SanitizeBodyForLog(rawBody));
                return MoMoQueryPaymentResult.Failure(
                    $"Phản hồi truy vấn MoMo không hợp lệ (HTTP {(int)response.StatusCode}).");
            }

            MoMoQueryResponse? momoResponse;
            try
            {
                momoResponse = JsonSerializer.Deserialize<MoMoQueryResponse>(rawBody, JsonOptions);
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex,
                    "MoMo query API returned non-JSON response (HTTP {StatusCode}) for {MoMoOrderId}: {Body}",
                    (int)response.StatusCode, momoOrderId, SanitizeBodyForLog(rawBody));
                return MoMoQueryPaymentResult.Failure("Phản hồi truy vấn MoMo không hợp lệ.");
            }

            if (momoResponse is null)
                return MoMoQueryPaymentResult.Failure("Không nhận được phản hồi truy vấn từ MoMo.");

            if (momoResponse.ResultCode is not int queryResultCode)
            {
                _logger.LogWarning(
                    "MoMo query response missing resultCode (HTTP {StatusCode}) for {MoMoOrderId}: {Body}",
                    (int)response.StatusCode, momoOrderId, SanitizeBodyForLog(rawBody));
                return MoMoQueryPaymentResult.Failure("Phản hồi truy vấn MoMo không hợp lệ (thiếu resultCode).");
            }

            if (queryResultCode == 0 && (momoResponse.Amount <= 0 || momoResponse.TransId <= 0))
            {
                _logger.LogWarning(
                    "MoMo query response resultCode=0 but missing amount/transId for {MoMoOrderId}: amount={Amount}, transId={TransId}",
                    momoOrderId, momoResponse.Amount, momoResponse.TransId);
                return MoMoQueryPaymentResult.Failure(
                    "Phản hồi truy vấn MoMo không hợp lệ (thiếu amount/transId).", queryResultCode);
            }

            return MoMoQueryPaymentResult.FromResponse(
                queryResultCode,
                momoResponse.Amount,
                momoResponse.TransId,
                momoResponse.Message ?? string.Empty);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "MoMo query API timed out for {MoMoOrderId}", momoOrderId);
            return MoMoQueryPaymentResult.Failure("Truy vấn MoMo quá thời gian chờ.");
        }
        catch (OperationCanceledException ex)
        {
            _logger.LogWarning(ex, "MoMo query API canceled for {MoMoOrderId}", momoOrderId);
            return MoMoQueryPaymentResult.Failure("Yêu cầu truy vấn MoMo đã bị hủy. Vui lòng thử lại.");
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "MoMo query API network error for {MoMoOrderId}", momoOrderId);
            return MoMoQueryPaymentResult.Failure("Không thể kết nối tới MoMo để kiểm tra giao dịch.");
        }
    }

    public bool VerifyCallbackSignature(MoMoCallbackPayload payload)
    {
        if (payload is null || !_options.IsConfigured) return false;
        if (string.IsNullOrWhiteSpace(payload.Signature)) return false;
        if (!string.Equals(payload.PartnerCode, _options.PartnerCode, StringComparison.Ordinal)) return false;

        var rawSignature = BuildCallbackRawSignature(
            _options.AccessKey,
            payload.Amount,
            payload.ExtraData ?? string.Empty,
            payload.Message ?? string.Empty,
            payload.OrderId ?? string.Empty,
            payload.OrderInfo ?? string.Empty,
            payload.OrderType ?? string.Empty,
            payload.PartnerCode ?? string.Empty,
            payload.PayType ?? string.Empty,
            payload.RequestId ?? string.Empty,
            payload.ResponseTime,
            payload.ResultCode,
            payload.TransId);

        var expectedHex = ComputeHmacSha256Hex(rawSignature, _options.SecretKey);
        var providedHex = payload.Signature.Trim().ToLowerInvariant();

        var expectedBytes = Encoding.UTF8.GetBytes(expectedHex);
        var providedBytes = Encoding.UTF8.GetBytes(providedHex);
        return expectedBytes.Length == providedBytes.Length
            && CryptographicOperations.FixedTimeEquals(expectedBytes, providedBytes);
    }

    public bool TryParseOrderId(string? momoOrderId, out int orderId)
    {
        orderId = 0;
        if (string.IsNullOrWhiteSpace(momoOrderId)) return false;
        if (!momoOrderId.StartsWith(OrderIdPrefix, StringComparison.Ordinal)) return false;

        var parts = momoOrderId.Split('_');
        if (parts.Length < 3) return false;
        if (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed <= 0)
            return false;
        if (string.IsNullOrWhiteSpace(parts[2]) || !parts[2].All(char.IsDigit))
            return false;

        orderId = parsed;
        return true;
    }

    public static string BuildCreateRawSignature(
        string accessKey,
        long amount,
        string extraData,
        string ipnUrl,
        string orderId,
        string orderInfo,
        string partnerCode,
        string redirectUrl,
        string requestId,
        string requestType)
        => string.Create(
            CultureInfo.InvariantCulture,
            $"accessKey={accessKey}&amount={amount}&extraData={extraData}&ipnUrl={ipnUrl}&orderId={orderId}&orderInfo={orderInfo}&partnerCode={partnerCode}&redirectUrl={redirectUrl}&requestId={requestId}&requestType={requestType}");

    public static string BuildCallbackRawSignature(
        string accessKey,
        long amount,
        string extraData,
        string message,
        string orderId,
        string orderInfo,
        string orderType,
        string partnerCode,
        string payType,
        string requestId,
        long responseTime,
        int resultCode,
        long transId)
        => string.Create(
            CultureInfo.InvariantCulture,
            $"accessKey={accessKey}&amount={amount}&extraData={extraData}&message={message}&orderId={orderId}&orderInfo={orderInfo}&orderType={orderType}&partnerCode={partnerCode}&payType={payType}&requestId={requestId}&responseTime={responseTime}&resultCode={resultCode}&transId={transId}");

    public static string BuildQueryRawSignature(
        string accessKey,
        string orderId,
        string partnerCode,
        string requestId)
        => string.Create(
            CultureInfo.InvariantCulture,
            $"accessKey={accessKey}&orderId={orderId}&partnerCode={partnerCode}&requestId={requestId}");

    public static string ComputeHmacSha256Hex(string rawData, string secretKey)
    {
        var keyBytes = Encoding.UTF8.GetBytes(secretKey);
        var dataBytes = Encoding.UTF8.GetBytes(rawData);
        using var hmac = new HMACSHA256(keyBytes);
        var hash = hmac.ComputeHash(dataBytes);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private sealed class MoMoCreateRequest
    {
        public string PartnerCode { get; init; } = string.Empty;
        public string PartnerName { get; init; } = string.Empty;
        public string StoreId { get; init; } = string.Empty;
        public string RequestId { get; init; } = string.Empty;
        public long Amount { get; init; }
        public string OrderId { get; init; } = string.Empty;
        public string OrderInfo { get; init; } = string.Empty;
        public string RedirectUrl { get; init; } = string.Empty;
        public string IpnUrl { get; init; } = string.Empty;
        public string Lang { get; init; } = "vi";
        public string ExtraData { get; init; } = string.Empty;
        public string RequestType { get; init; } = "payWithMethod";
        public bool AutoCapture { get; init; } = true;
        public string Signature { get; init; } = string.Empty;
    }

    private string ResolveQueryEndpoint()
    {
        if (!string.IsNullOrWhiteSpace(_options.QueryEndpoint))
            return _options.QueryEndpoint.Trim();
        var createEndpoint = _options.Endpoint.Trim();
        if (createEndpoint.EndsWith("/create", StringComparison.OrdinalIgnoreCase))
            return createEndpoint[..^"/create".Length] + "/query";
        return createEndpoint.TrimEnd('/') + "/query";
    }

    private sealed class MoMoQueryRequest
    {
        public string PartnerCode { get; init; } = string.Empty;
        public string RequestId { get; init; } = string.Empty;
        public string OrderId { get; init; } = string.Empty;
        public string Lang { get; init; } = "vi";
        public string Signature { get; init; } = string.Empty;
    }

    private static readonly Regex SensitiveJsonValueRegex = new(
        "(\"(?:accessKey|secretKey|signature|payUrl|qrCodeUrl|deeplink|token)\"\\s*:\\s*\")[^\"]*(\")",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// Bounded, single-line log representation of a MoMo response body: sensitive fields are
    /// redacted and long bodies are truncated so gateway error pages never leak credentials or
    /// flood logs.
    /// </summary>
    private static string SanitizeBodyForLog(string? body, int maxLength = 300)
    {
        if (string.IsNullOrWhiteSpace(body)) return "<empty>";
        var prefix = body.Length > 1024 ? body[..1024] : body;
        prefix = SensitiveJsonValueRegex.Replace(prefix, "$1[redacted]$2");
        var singleLine = Regex.Replace(prefix, @"\s+", " ").Trim();
        return singleLine.Length > maxLength
            ? singleLine[..maxLength] + "…(truncated)"
            : singleLine;
    }

    private sealed class MoMoQueryResponse
    {
        public int? ResultCode { get; init; }
        public long Amount { get; init; }
        public long TransId { get; init; }
        public string? Message { get; init; }
    }

    private sealed class MoMoCreateResponse
    {
        public int? ResultCode { get; init; }
        public string? Message { get; init; }
        public string? PayUrl { get; init; }
        public string? QrCodeUrl { get; init; }
        public string? Deeplink { get; init; }
    }
}
