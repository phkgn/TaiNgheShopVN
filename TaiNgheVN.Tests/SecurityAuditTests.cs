using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;
using TaiNgheVN.Core.Security;
using TaiNgheVN.Core.Utilities;
using TaiNgheVN.Web.Services;
using Xunit;

namespace TaiNgheVN.Tests;

/// <summary>
/// Automated security verification covering the 10-point OWASP & Business Logic hardening plan:
/// Stealth Admin 404, Zero Stack Trace routing, XSS sanitization, Formula Injection,
/// File Upload magic bytes, and JWT tampering resistance.
/// </summary>
public class SecurityAuditTests
{
    private static ClaimsPrincipal MakeUser(params string[] roles)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, "user-1") };
        claims.AddRange(roles.Select(r => new Claim(ClaimTypes.Role, r)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"));
    }

    private static ClaimsPrincipal Anonymous() => new(new ClaimsIdentity());

    [Theory]
    [InlineData("/Admin")]
    [InlineData("/Admin/Dashboard")]
    [InlineData("/Admin/Users")]
    [InlineData("/Admin/Coupons/Edit/1")]
    [InlineData("/Admin/Products")]
    [InlineData("/hubs/admin")]
    [InlineData("/Products/Create")]
    [InlineData("/Products/Edit/1")]
    [InlineData("/Products/Delete/1")]
    [InlineData("/Orders")]
    [InlineData("/Orders/Index")]
    public void StealthAdmin_HidesAdminRoutesAs404_ForAnonymousAndCustomer(string path)
    {
        Assert.True(SecurityGuards.ShouldStealthHideAs404(new PathString(path), Anonymous()));
        Assert.True(SecurityGuards.ShouldStealthHideAs404(new PathString(path), MakeUser("Customer")));
    }

    [Theory]
    [InlineData("/Admin/Users")]
    [InlineData("/Admin/Users/EditRole/abc")]
    [InlineData("/Admin/Users/ToggleLock/abc")]
    public void StealthAdmin_HidesUserManagementFromManager(string path)
    {
        Assert.True(SecurityGuards.ShouldStealthHideAs404(new PathString(path), MakeUser("Manager")));
        Assert.False(SecurityGuards.ShouldStealthHideAs404(new PathString(path), MakeUser("Admin")));
    }

    [Theory]
    [InlineData("/Admin/Dashboard")]
    [InlineData("/Admin/Products")]
    [InlineData("/Admin/Coupons")]
    [InlineData("/Admin/Orders")]
    [InlineData("/hubs/admin")]
    [InlineData("/Products/Edit/5")]
    public void StealthAdmin_AllowsStaffAndAdminOnStaffRoutes(string path)
    {
        Assert.False(SecurityGuards.ShouldStealthHideAs404(new PathString(path), MakeUser("Manager")));
        Assert.False(SecurityGuards.ShouldStealthHideAs404(new PathString(path), MakeUser("Admin")));
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/Products")]
    [InlineData("/Products/Details/29")]
    [InlineData("/Orders/Details/144")]
    [InlineData("/Account/Login")]
    [InlineData("/api/products")]
    public void StealthAdmin_NeverHidesPublicOrCustomerRoutes(string path)
    {
        Assert.False(SecurityGuards.ShouldStealthHideAs404(new PathString(path), Anonymous()));
        Assert.False(SecurityGuards.ShouldStealthHideAs404(new PathString(path), MakeUser("Customer")));
    }

    [Fact]
    public void IsJsonOrAjaxRequest_DistinguishesApiAjaxFromHtml()
    {
        var apiCtx = new DefaultHttpContext();
        apiCtx.Request.Path = "/api/orders/1";
        Assert.True(SecurityGuards.IsJsonOrAjaxRequest(apiCtx.Request));

        var ajaxCtx = new DefaultHttpContext();
        ajaxCtx.Request.Path = "/Checkout/SummaryJson";
        ajaxCtx.Request.Headers.XRequestedWith = "XMLHttpRequest";
        Assert.True(SecurityGuards.IsJsonOrAjaxRequest(ajaxCtx.Request));

        var htmlCtx = new DefaultHttpContext();
        htmlCtx.Request.Path = "/Products/Details/1";
        htmlCtx.Request.Headers.Accept = "text/html,application/xhtml+xml";
        Assert.False(SecurityGuards.IsJsonOrAjaxRequest(htmlCtx.Request));
    }

    [Theory]
    [InlineData("<script>alert(1)</script><p>Safe</p>")]
    [InlineData("<img src=x onerror=\"alert('xss')\" />")]
    [InlineData("<a href=\"javascript:alert(1)\">click</a>")]
    [InlineData("<svg onload=\"fetch('/evil')\"></svg>")]
    public void HtmlSanitizer_StripsDangerousXssPayloads(string dirty)
    {
        var clean = HtmlSanitizer.Sanitize(dirty);
        Assert.DoesNotContain("<script", clean, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("onerror", clean, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("onload", clean, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("javascript:", clean, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("=CMD|' /C calc'!A0")]
    [InlineData("+1+1")]
    [InlineData("-2+3")]
    [InlineData("@SUM(A1:A10)")]
    public void FormulaInjection_NeutralizedInCsvAndExcel(string payload)
    {
        var excel = ReportExporter.SanitizeExcelCell(payload);
        Assert.StartsWith("'", excel);

        var csv = CsvFormat.Escape(payload);
        Assert.DoesNotMatch("^\"?[=+\\-@]", csv);
    }

    [Fact]
    public void UploadValidator_RejectsFakeExtensionAndSvgScript_AcceptsValidPng()
    {
        // Fake JPG containing PHP/script bytes
        var fakeBytes = Encoding.UTF8.GetBytes("<?php echo 'pwn'; ?>");
        var fakeFile = new FormFile(new MemoryStream(fakeBytes), 0, fakeBytes.Length, "file", "shell.jpg");
        Assert.NotNull(UploadValidator.Validate(fakeFile));

        // SVG containing script
        var svgBytes = Encoding.UTF8.GetBytes("<svg onload='alert(1)'></svg>");
        var svgFile = new FormFile(new MemoryStream(svgBytes), 0, svgBytes.Length, "file", "logo.svg");
        Assert.NotNull(UploadValidator.Validate(svgFile));

        // Valid PNG magic bytes (89 50 4E 47 0D 0A 1A 0A)
        var pngBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0 };
        var pngFile = new FormFile(new MemoryStream(pngBytes), 0, pngBytes.Length, "file", "headphone.png");
        Assert.Null(UploadValidator.Validate(pngFile));
    }

    [Fact]
    public void JwtService_RejectsTamperedRoleToken()
    {
        var cfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:Key"] = "SUPER-SECRET-TEST-KEY-AT-LEAST-32-BYTES!!",
                ["Jwt:Issuer"] = "TaiNgheVN",
                ["Jwt:Audience"] = "TaiNgheVN-Mobile"
            })
            .Build();

        var jwt = new JwtService(cfg);
        Assert.True(jwt.IsEnabled);

        var token = jwt.CreateToken("cust-1", "cust@tainghe.vn", new[] { "Customer" });
        var parts = token.Split('.');
        Assert.Equal(3, parts.Length);

        // Attacker tampers payload changing Customer -> Admin without knowing secret key
        var payloadJson = Encoding.UTF8.GetString(Base64UrlEncoder.DecodeBytes(parts[1]));
        var forgedPayload = payloadJson.Replace("Customer", "Admin");
        var forgedToken = $"{parts[0]}.{Base64UrlEncoder.Encode(forgedPayload)}.{parts[2]}";

        var handler = new JwtSecurityTokenHandler();
        var validationParams = new TokenValidationParameters
        {
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = jwt.SecurityKey,
            ValidAlgorithms = new[] { SecurityAlgorithms.HmacSha256 },
            ValidateIssuer = true,
            ValidIssuer = jwt.Issuer,
            ValidateAudience = true,
            ValidAudience = jwt.Audience,
            ValidateLifetime = true
        };

        // Original token succeeds
        handler.ValidateToken(token, validationParams, out _);

        // Tampered token MUST throw SecurityTokenInvalidSignatureException
        Assert.ThrowsAny<SecurityTokenException>(() => handler.ValidateToken(forgedToken, validationParams, out _));
    }
}
