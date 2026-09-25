using TaiNgheVN.Core.Entities;

namespace TaiNgheVN.Core.Interfaces;

/// <summary>
/// Generic repository contract — keeps data-access concerns out of Core.
/// </summary>
public interface IRepository<T> where T : class
{
    Task<T?> GetByIdAsync(int id);
    Task<IEnumerable<T>> GetAllAsync();
    Task AddAsync(T entity);
    void Update(T entity);
    void Delete(T entity);
    Task<int> SaveChangesAsync();
}
