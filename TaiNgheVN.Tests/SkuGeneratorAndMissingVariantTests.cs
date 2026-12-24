using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Utilities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Areas.Admin.Models;
using Xunit;
using AdminProductsController = TaiNgheVN.Web.Areas.Admin.Controllers.ProductsController;

namespace TaiNgheVN.Tests;

public class SkuGeneratorAndMissingVariantTests
{
    [Theory]
    [InlineData("Tanchjim", "Tanchjim Kara", "TANC-KARA")]
    [InlineData("Sony", "Sony WH-1000XM5", "SONY-WH1000")]
    [InlineData("Audio-Technica", "Audio-Technica ATH-M50xBT2", "AUDI-ATHM50")]
    [InlineData("TaiNgheVN", "Đệm Pad Tai Nghe Sony", "TAIN-DEMPAD")]
    [InlineData(null, "Moondrop Aria 2", "MOON-MOONDR")]
    [InlineData("", "", "ITEM-MODEL")]
    public void BuildPrefix_FollowsBrand4Model6Rule(string? brand, string? name, string expectedPrefix)
    {
        Assert.Equal(expectedPrefix, SkuGenerator.BuildPrefix(brand, name));
    }

    [Fact]
    public void GenerateNext_IncrementsSequenceAndAvoidsCaseInsensitiveCollisions()
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "sony-wh1000-01",
            "SONY-WH1000-02"
        };

        var third = SkuGenerator.GenerateNext("Sony", "Sony WH-1000XM6", existing);
        var fourth = SkuGenerator.GenerateNext("Sony", "Sony WH-1000XM6", existing);

        Assert.Equal("SONY-WH1000-03", third);
        Assert.Equal("SONY-WH1000-04", fourth);
        Assert.Contains("SONY-WH1000-03", existing);
        Assert.Contains("SONY-WH1000-04", existing);
    }

    [Fact]
    public async Task AdminProductsIndex_ListsMissingVariantNamesAndFiltersNoVariant()
    {
        await using var conn = new SqliteConnection("DataSource=:memory:");
        await conn.OpenAsync();
        var opts = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(conn).Options;
        await using var db = new AppDbContext(opts);
        await db.Database.MigrateAsync();

        var cat = new Category { Name = "IEM" };
        db.Categories.Add(cat);
        await db.SaveChangesAsync();

        var withVariant = new Product
        {
            Name = "Sony WH-1000XM5",
            Brand = "Sony",
            Price = 7990000,
            Stock = 5,
            CategoryId = cat.Id,
            Variants =
            [
                new ProductVariant { Color = "Đen", OptionName = "Mặc định", Stock = 5, SKU = "SONY-WH1000-01" }
            ]
        };
        var missingA = new Product
        {
            Name = "Tanchjim Kara",
            Brand = "Tanchjim",
            Price = 4999000,
            Stock = 11,
            CategoryId = cat.Id
        };
        var missingB = new Product
        {
            Name = "Moondrop Blessing 3",
            Brand = "Moondrop",
            Price = 7500000,
            Stock = 3,
            CategoryId = cat.Id
        };
        db.Products.AddRange(withVariant, missingA, missingB);
        await db.SaveChangesAsync();

        var controller = new AdminProductsController(db);

        var indexResult = Assert.IsType<ViewResult>(await controller.Index(null, null, null));
        var missingList = Assert.IsType<List<MissingVariantProductItem>>((object)controller.ViewBag.ProductsWithoutVariants);
        Assert.Equal(2, (int)controller.ViewBag.ProductsWithoutVariantsCount);
        Assert.Equal(new[] { "Moondrop Blessing 3", "Tanchjim Kara" }, missingList.Select(x => x.Name).ToArray());
        Assert.Contains(missingList, x => x.Id == missingA.Id);
        Assert.Contains(missingList, x => x.Id == missingB.Id);
        Assert.Contains(Assert.IsType<List<Product>>(indexResult.Model), p => p.Id == withVariant.Id);

        var filteredResult = Assert.IsType<ViewResult>(await controller.Index(null, null, "novariant"));
        var filteredModel = Assert.IsType<List<Product>>(filteredResult.Model);
        Assert.Equal(2, filteredModel.Count);
        Assert.DoesNotContain(filteredModel, p => p.Id == withVariant.Id);
    }
}
