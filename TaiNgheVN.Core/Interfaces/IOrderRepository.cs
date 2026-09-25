using TaiNgheVN.Core.Entities;

namespace TaiNgheVN.Core.Interfaces;

public interface IOrderRepository : IRepository<Order>
{
    Task<Order?> GetByIdWithItemsAsync(int id);
    Task<IEnumerable<Order>> GetByStatusAsync(OrderStatus status);
}
