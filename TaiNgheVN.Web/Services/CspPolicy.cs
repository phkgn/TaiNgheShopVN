using System.Security.Cryptography;

namespace TaiNgheVN.Web.Services;

/// <summary>
/// Per-request Content-Security-Policy nonce. A fresh 128-bit unguessable value is generated for
/// every HTTP request; Razor renders the same value into inline &lt;script nonce&gt;/&lt;style nonce&gt;
/// attributes through <see cref="HttpContextCspExtensions.GetCspNonce"/>.
/// </summary>
public static class CspNonce
{
    public const string ItemsKey = "__TaiNgheVN_CspNonce";
    public const int ByteLength = 16;

    public static string GetOrCreate(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Items.TryGetValue(ItemsKey, out var existing) && existing is string value && value.Length > 0)
        {
            return value;
        }

        var nonce = Create();
        context.Items[ItemsKey] = nonce;
        return nonce;
    }

    public static string Create()
    {
        // Base64url keeps the value safe for both CSP source expressions and HTML attributes.
        return Convert.ToBase64String(RandomNumberGenerator.GetBytes(ByteLength))
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
    }
}

public static class HttpContextCspExtensions
{
    public static string GetCspNonce(this HttpContext context) => CspNonce.GetOrCreate(context);
}

/// <summary>
/// Single source of truth for the security headers CSP. No 'unsafe-inline': inline scripts and
/// styles must carry the per-request nonce; inline event handlers/style attributes are forbidden
/// (external CSS classes + delegated listeners instead), and third-party scripts are self-hosted.
/// </summary>
public static class CspPolicy
{
    public const string HeaderName = "Content-Security-Policy";

    // External image provider used by BankTransfer checkout: VietQrOptions.BuildQrImageUrl
    // renders https://img.vietqr.io/... in Checkout/Success. Keep this exact origin; never a
    // blanket https: or wildcard.
    public const string VietQrImageOrigin = "https://img.vietqr.io";

    public static string BuildHeader(string nonce, IEnumerable<string> formActionOrigins)
    {
        if (string.IsNullOrWhiteSpace(nonce))
        {
            throw new ArgumentException("CSP nonce is required.", nameof(nonce));
        }

        var formAction = string.Join(' ', (formActionOrigins ?? Array.Empty<string>())
            .Where(origin => !string.IsNullOrWhiteSpace(origin)));
        if (string.IsNullOrWhiteSpace(formAction))
        {
            formAction = "'self'";
        }

        return
            "default-src 'self'; " +
            $"img-src 'self' data: {VietQrImageOrigin}; " +
            $"style-src 'self' 'nonce-{nonce}' https://fonts.googleapis.com https://cdn.jsdelivr.net; " +
            "style-src-attr 'none'; " +
            "font-src 'self' data: https://fonts.gstatic.com https://cdn.jsdelivr.net; " +
            $"script-src 'self' 'nonce-{nonce}'; " +
            "script-src-attr 'none'; " +
            "object-src 'none'; " +
            "connect-src 'self' ws: wss: https://fonts.googleapis.com https://fonts.gstatic.com https://cdn.jsdelivr.net; " +
            "frame-ancestors 'none'; base-uri 'self'; " +
            $"form-action {formAction}";
    }
}
