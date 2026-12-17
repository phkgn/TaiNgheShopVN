using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Infrastructure.Data;

namespace TaiNgheVN.Infrastructure.Repositories;

public class OrderRepository : Repository<Order>, IOrderRepository
{
    public OrderRepository(AppDbContext context) : base(context) { }

    /// <summary>
    /// Override <see cref="Repository{Order}.GetAllAsync"/> so calls through
    /// <see cref="IOrderRepository"/> / <see cref="IRepository{Order}"/> always load
    /// OrderItems + Product and return newest-first with a deterministic Id tie-breaker.
    /// </summary>
    public override async Task<IEnumerable<Order>> GetAllAsync()
        => await _dbSet
            .AsNoTracking()
            .Include(o => o.OrderItems)
            .ThenInclude(oi => oi.Product)
            .OrderByDescending(o => o.OrderDate)
            .ThenByDescending(o => o.Id)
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
