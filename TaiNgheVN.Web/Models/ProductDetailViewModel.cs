using TaiNgheVN.Core.Entities;

namespace TaiNgheVN.Web.Models;

public class ProductDetailViewModel
{
    public Product Product { get; set; } = null!;
    public IEnumerable<Review> Reviews { get; set; } = [];
    public IEnumerable<Product> RelatedProducts { get; set; } = [];
    public IEnumerable<ProductImage> GalleryImages { get; set; } = [];
    public double AverageRating { get; set; }
    public int ReviewCount { get; set; }
    public bool UserCanReview { get; set; }
    public bool IsInWishlist { get; set; }
}
