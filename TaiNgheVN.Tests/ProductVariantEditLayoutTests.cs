using System.Text.RegularExpressions;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression: components.css defines .variant-row { display:flex } for product detail chips.
/// Admin Edit variant table rows must not reuse that class or each tr wraps its tds in a flex layout.
/// </summary>
public class ProductVariantEditLayoutTests
{
    [Fact]
    public void Edit_variant_table_uses_distinct_row_class_not_detail_variant_row()
    {
        var edit = File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "Views", "Products", "Edit.cshtml"));
        var details = File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "Views", "Products", "Details.cshtml"));
        var css = File.ReadAllText(ResolveRepoFile("TaiNgheVN.Web", "wwwroot", "css", "components.css"));

        Assert.Contains(".variant-row { display: flex; flex-wrap: wrap; gap: 8px; }", css);
        Assert.Contains("<div class=\"variant-row\"", details);

        Assert.DoesNotContain("<tr class=\"variant-row\">", edit);
        Assert.DoesNotContain("tr.className = 'variant-row'", edit);
        Assert.DoesNotContain("querySelectorAll('tr.variant-row')", edit);
        Assert.Matches(new Regex("class=\"[^\"]*variant-edit-row[^\"]*\""), edit);
        Assert.Contains("variant-edit-row", edit);
    }

    private static string ResolveRepoFile(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "TaiNgheVN.sln")))
                return Path.Combine(new[] { dir.FullName }.Concat(parts).ToArray());
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Không tìm thấy thư mục repo.");
    }
}
