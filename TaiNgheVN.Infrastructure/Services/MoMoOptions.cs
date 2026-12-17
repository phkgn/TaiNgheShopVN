namespace TaiNgheVN.Infrastructure.Services;

/// <summary>
/// Configuration for MoMo Payment Gateway v2 (bound from "MoMo" section / env vars MoMo__*).
/// </summary>
public sealed class MoMoOptions
{
    public const string SectionName = "MoMo";

    public string Endpoint { get; set; } = "https://test-payment.momo.vn/v2/gateway/api/create";
    public string? QueryEndpoint { get; set; }
    public string PartnerCode { get; set; } = string.Empty;
    public string AccessKey { get; set; } = string.Empty;
    public string SecretKey { get; set; } = string.Empty;
    public string RequestType { get; set; } = "payWithMethod";
    public string Language { get; set; } = "vi";

    /// <summary>
    /// Optional public HTTPS base URL (e.g. ngrok/cloudflared tunnel) used to build ipnUrl
    /// when testing server-to-server IPN callbacks from localhost.
    /// </summary>
    public string? IpnBaseUrl { get; set; }

    public long MinAmount { get; set; } = 1_000;
    public long MaxAmount { get; set; } = 50_000_000;
}
