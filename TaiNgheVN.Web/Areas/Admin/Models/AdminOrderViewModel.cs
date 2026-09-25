using TaiNgheVN.Core.Entities;

namespace TaiNgheVN.Web.Areas.Admin.Models;

public class AdminOrderListViewModel
{
    public List<Order> Orders { get; set; } = new();
    public int CurrentPage { get; set; }
    public int TotalPages { get; set; }
    public int TotalOrders { get; set; }
    public OrderStatus? FilterStatus { get; set; }
    public string? SearchQuery { get; set; }
}
