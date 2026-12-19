using System.Text.RegularExpressions;
using TaiNgheVN.Core.Entities;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression guard for unreadable status badges:
/// components.css overrides Bootstrap's white badge text with dark ink, so every
/// background utility emitted by badge helpers (e.g. PaymentStatus.Refunded -> bg-dark)
/// must have an explicit .badge.bg-* colour override, and every badge--* modifier used
/// in views must be defined.
/// </summary>
public class AuditFix_UI_BadgeContrast_Tests
{
    [Fact]
    public void ComponentsCss_StylesEveryBadgeBackgroundVariantEmittedByHelpers()
    {
        var css = ReadComponentsCss();
        var variants = new HashSet<string>(StringComparer.Ordinal);

        foreach (var status in Enum.GetValues<PaymentStatus>())
            AddBgVariants(variants, PaymentStatusHelper.GetBadgeClass(status));
        foreach (var status in Enum.GetValues<OrderStatus>())
            AddBgVariants(variants, OrderStateMachine.GetStatusBadgeClass(status));
        foreach (var method in Enum.GetValues<PaymentMethod>())
            AddBgVariants(variants, PaymentMethodHelper.GetBadgeClass(method));

        Assert.Contains("bg-dark", variants);
        foreach (var variant in variants)
        {
            var body = FindRuleBody(css, ".badge." + variant);
            Assert.True(
                body is not null,
                $"Missing .badge.{variant} override in components.css; Bootstrap background would pair with .badge dark ink.");
            Assert.Matches(@"background\s*:", body!);
            Assert.Matches(@"color\s*:", body);
        }
    }

    [Fact]
    public void ComponentsCss_DefinesEveryBadgeModifierUsedInViews()
    {
        var css = ReadComponentsCss();
        var root = FindRepoRoot();
        var viewRoots = new[]
        {
            Path.Combine(root, "TaiNgheVN.Web", "Views"),
            Path.Combine(root, "TaiNgheVN.Web", "Areas", "Admin", "Views")
        };

        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in viewRoots.Where(Directory.Exists).SelectMany(d => Directory.GetFiles(d, "*.cshtml", SearchOption.AllDirectories)))
        {
            foreach (Match m in Regex.Matches(File.ReadAllText(file), @"\bbadge--[a-z]+\b"))
                used.Add(m.Value);
        }

        Assert.NotEmpty(used);
        foreach (var modifier in used)
        {
            Assert.True(
                FindRuleBody(css, "." + modifier) is not null,
                $"Missing .{modifier} definition in components.css.");
        }
    }

    private static string? FindRuleBody(string css, string selector)
    {
        var withoutComments = Regex.Replace(css, @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);
        foreach (Match rule in Regex.Matches(withoutComments, @"([^{}]+)\{([^{}]*)\}"))
        {
            var selectors = rule.Groups[1].Value.Split(',');
            if (selectors.Any(s => s.Trim().Equals(selector, StringComparison.Ordinal)))
                return rule.Groups[2].Value;
        }
        return null;
    }

    private static void AddBgVariants(HashSet<string> variants, string badgeClass)
    {
        foreach (var token in badgeClass.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (token.StartsWith("bg-", StringComparison.Ordinal))
                variants.Add(token);
        }
    }

    private static string ReadComponentsCss()
        => File.ReadAllText(Path.Combine(FindRepoRoot(), "TaiNgheVN.Web", "wwwroot", "css", "components.css"))
            .Replace("\r\n", "\n");

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "TaiNgheVN.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repository root (TaiNgheVN.sln).");
    }
}
