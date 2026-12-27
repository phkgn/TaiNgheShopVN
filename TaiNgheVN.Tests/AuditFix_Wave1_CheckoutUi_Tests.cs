using System.Text.RegularExpressions;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for Wave 1 checkout UI fixes:
/// - A1: keep QuoteSignature in the PlaceOrder form and reload checkout when the mini-cart mutates.
/// - F2: pressing Enter in the coupon input applies the coupon instead of submitting PlaceOrder.
/// - F3: show "Chưa tính phí" until a shipping quote exists, and ignore stale/failed quote responses.
/// </summary>
public class AuditFix_Wave1_CheckoutUi_Tests
{
    private static string ResolveRepoFile(params string[] relativePath)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(new[] { dir.FullName }.Concat(relativePath).ToArray());
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException("Repo file not found for test: " + string.Join('/', relativePath));
    }

    private static string ReadNormalized(params string[] relativePath)
        => File.ReadAllText(ResolveRepoFile(relativePath)).Replace("\r\n", "\n");

    private static string CheckoutView()
        => ReadNormalized("TaiNgheVN.Web", "Views", "Checkout", "Index.cshtml");

    private static string SiteJs()
        => ReadNormalized("TaiNgheVN.Web", "wwwroot", "js", "site.js");

    private static string Slice(string source, string startMarker, string endMarker)
    {
        var start = source.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Start marker not found: {startMarker}");
        var end = source.IndexOf(endMarker, start, StringComparison.Ordinal);
        Assert.True(end > start, $"End marker not found after start: {endMarker}");
        return source.Substring(start, end - start);
    }

    // ---------------------------------------------------------------------
    // A1 frontend: QuoteSignature hidden input + checkout mini-cart reload
    // ---------------------------------------------------------------------

    [Fact]
    public void CheckoutIndex_PlaceOrderForm_RendersQuoteSignatureHiddenInput()
    {
        var view = CheckoutView();
        var form = Slice(view, "<form asp-action=\"PlaceOrder\"", "</form>");

        var hidden = Regex.Match(
            form,
            @"<input\b[^>]*type=""hidden""[^>]*name=""QuoteSignature""[^>]*id=""checkoutQuoteSignature""[^>]*value=""@quoteSignature""[^>]*/?>",
            RegexOptions.Singleline | RegexOptions.IgnoreCase);
        Assert.True(hidden.Success, "PlaceOrder form must include the QuoteSignature hidden input bound to @quoteSignature.");

        // Compiled both before and after Task 1A adds the ViewModel properties: the view must
        // resolve them defensively through reflection with a fallback.
        Assert.Contains("GetProperty(\"QuoteSignature\")", view);
        Assert.Contains("GetProperty(\"HasShippingQuote\")", view);
        Assert.Contains("as string ?? \"\"", view);
    }

    [Fact]
    public void SiteJs_MiniCartRemoveAndQuantity_ReloadCheckoutOnSuccess()
    {
        var js = SiteJs();
        var block = Slice(js, "function isCheckoutPage()", "window.refreshMiniCart = refreshMiniCart;");

        var checkoutCheck = Regex.Match(
            block,
            @"function isCheckoutPage\(\)\s*\{\s*return window\.location\.pathname\.toLowerCase\(\)\.startsWith\('/checkout'\);\s*\}",
            RegexOptions.Singleline);
        Assert.True(checkoutCheck.Success, "site.js must detect the checkout page via lowercased pathname starting with '/checkout'.");

        // Remove path: on success and on checkout, reload before refreshMiniCart.
        var removeMatch = Regex.Match(
            block,
            @"if \(e\.target\.closest\('\.mini-remove'\)\) \{(?<body>.*?)\n\s*return;",
            RegexOptions.Singleline);
        Assert.True(removeMatch.Success, "Mini-cart remove branch must exist.");
        var removeBody = removeMatch.Groups["body"].Value;
        Assert.Contains("isCheckoutPage()", removeBody);
        Assert.Contains("window.location.reload()", removeBody);
        Assert.True(
            removeBody.IndexOf("window.location.reload()", StringComparison.Ordinal) <
            removeBody.IndexOf("await refreshMiniCart()", StringComparison.Ordinal),
            "Checkout reload must happen before refreshMiniCart on mini-cart remove.");

        // Quantity path: on success and on checkout, reload instead of only refreshing the offcanvas.
        var qtyMatch = Regex.Match(
            block,
            @"const btn = e\.target\.closest\('\.mini-qty'\);(?<body>.*?)await refreshMiniCart\(\);",
            RegexOptions.Singleline);
        Assert.True(qtyMatch.Success, "Mini-cart quantity branch must exist.");
        var qtyBody = qtyMatch.Groups["body"].Value;
        Assert.Contains("isCheckoutPage()", qtyBody);
        Assert.Contains("window.location.reload()", qtyBody);
        Assert.Matches(@"else if \(isCheckoutPage\(\)\)\s*\{\s*window\.location\.reload\(\);\s*return;\s*\}", qtyBody);
    }

    // ---------------------------------------------------------------------
    // F2: Enter in coupon input applies coupon, not PlaceOrder; guard button
    // ---------------------------------------------------------------------

    [Fact]
    public void CheckoutIndex_CouponEnter_AppliesCouponWithoutSubmittingForm()
    {
        var view = CheckoutView();
        var couponBlock = Slice(view, "// Coupon at checkout", "// Double-submit guard");

        var keydown = Regex.Match(
            couponBlock,
            @"couponInput\.addEventListener\('keydown',\s*function \(e\) \{(?<body>.*?)\}\);\s*\}",
            RegexOptions.Singleline);
        Assert.True(keydown.Success, "Coupon input must have a keydown listener.");

        var body = keydown.Groups["body"].Value;
        Assert.Contains("e.key !== 'Enter'", body);
        Assert.Contains("e.preventDefault()", body);
        Assert.Contains("e.stopPropagation()", body);
        Assert.Contains("couponButton.click()", body);
    }

    [Fact]
    public void CheckoutIndex_CouponFetch_DisablesPlaceOrderWhileInFlight()
    {
        var view = CheckoutView();
        var couponBlock = Slice(view, "// Coupon at checkout", "// Double-submit guard");

        var fetchIndex = couponBlock.IndexOf("await fetch('/Cart/ApplyCouponJson'", StringComparison.Ordinal);
        var disableIndex = couponBlock.IndexOf("placeOrderBtn.disabled = true", StringComparison.Ordinal);
        Assert.True(fetchIndex > 0, "Coupon apply must call /Cart/ApplyCouponJson.");
        Assert.True(disableIndex > 0, "Coupon apply must disable #btnPlaceOrder while the request is in flight.");
        Assert.True(disableIndex < fetchIndex, "#btnPlaceOrder must be disabled before starting the coupon fetch.");

        Assert.Matches(@"let willReload = false;", couponBlock);
        Assert.Matches(@"if \(data\.success\)\s*\{\s*willReload = true;", couponBlock);
        var finallyMatch = Regex.Match(
            couponBlock,
            @"finally\s*\{\s*if \(!willReload\)\s*\{(?<finallyBody>.*?)\}\s*\}",
            RegexOptions.Singleline);
        Assert.True(finallyMatch.Success, "Coupon apply must re-enable the button in a finally guard.");
        Assert.Contains("placeOrderBtn.disabled = false", finallyMatch.Groups["finallyBody"].Value);
    }

    // ---------------------------------------------------------------------
    // F3: shipping fee placeholder + stale/failed quote handling
    // ---------------------------------------------------------------------

    [Fact]
    public void CheckoutIndex_ShipFee_ShowsUnquotedPlaceholderUntilQuoted()
    {
        var view = CheckoutView();
        Assert.Contains(
            "@(hasShippingQuote ? (Model.ShippingFee == 0 ? \"Miễn phí\" : Model.ShippingFee.ToString(\"N0\") + \" ₫\") : \"Chưa tính phí\")",
            view);
        Assert.Contains("GetProperty(\"HasShippingQuote\")", view);
    }

    [Fact]
    public void CheckoutIndex_RefreshShip_IgnoresStaleResponsesAndResetsOnFailure()
    {
        var view = CheckoutView();
        var block = Slice(view, "let shipRequestSeq = 0;", "let locationPicker = null;");

        Assert.Contains("const requestSeq = ++shipRequestSeq;", block);

        var placeholder = Regex.Match(
            block,
            @"function showUnquotedShip\(\) \{(?<body>.*?)\}",
            RegexOptions.Singleline);
        Assert.True(placeholder.Success, "showUnquotedShip helper must exist.");
        var placeholderBody = placeholder.Groups["body"].Value;
        Assert.Contains("shipEl.textContent = 'Chưa tính phí'", placeholderBody);
        Assert.Contains("note.textContent = ''", placeholderBody);

        // Missing province/district resets to unquoted state.
        Assert.Matches(
            @"if \(!province \|\| !district\) \{\s*showUnquotedShip\(\);\s*return;\s*\}",
            block);

        // Responses arriving after a newer request are discarded.
        var staleChecks = Regex.Matches(block, @"requestSeq !== shipRequestSeq");
        Assert.True(staleChecks.Count >= 1, "Stale responses must be ignored with the monotonic request sequence.");

        // Non-OK / failed API response resets instead of leaving stale fee numbers.
        Assert.Matches(
            @"if \(!res\.ok \|\| !data \|\| data\.success === false\) \{\s*showUnquotedShip\(\);\s*return;\s*\}",
            block);

        // Network/fetch failure resets as well.
        Assert.Matches(
            @"catch \(e\) \{\s*if \(requestSeq === shipRequestSeq\) showUnquotedShip\(\);\s*\}",
            block);
    }
}
