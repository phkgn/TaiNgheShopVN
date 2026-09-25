using TaiNgheVN.Core.Entities;

namespace TaiNgheVN.Web.Models;

public class HomeViewModel
{
    public IEnumerable<Product> FeaturedProducts { get; set; } = [];
    public IEnumerable<Product> SaleProducts { get; set; } = [];
    public IEnumerable<Banner> Banners { get; set; } = [];
    public IEnumerable<Category> Categories { get; set; } = [];
}
