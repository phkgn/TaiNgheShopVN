using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Infrastructure.Data;

namespace TaiNgheVN.Infrastructure.Repositories;

public class OrderRepository : Repository<Order>, IOrderRepository
{
    public OrderRepository(AppDbContext context) : base(context) { }

    /// <summary>
    /// Override to always include OrderItems + Product navigation properties.
    /// </summary>
    public new async Task<IEnumerable<Order>> GetAllAsync()
        => await _dbSet
            .Include(o => o.OrderItems)
            .ThenInclude(oi => oi.Product)
            .OrderByDescending(o => o.OrderDate)
            .ToListAsync();

    public async Task<Order?> GetByIdWithItemsAsync(int id)
        => await _dbSet
            .Include(o => o.OrderItems)
            .ThenInclude(oi => oi.Product)
            .FirstOrDefaultAsync(o => o.Id == id);

    public async Task<IEnumerable<Order>> GetByStatusAsync(OrderStatus status)
        => await _dbSet.Where(o => o.Status == status)
                       .Include(o => o.OrderItems)
                       .ThenInclude(oi => oi.Product)
                       .ToListAsync();
}
