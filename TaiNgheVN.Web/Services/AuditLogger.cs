using System.Text.Json;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;

namespace TaiNgheVN.Web.Services;

/// <summary>Ghi nhật ký kiểm toán tập trung.</summary>
public class AuditLogger
{
    private readonly AppDbContext _db;
    private readonly IHttpContextAccessor _http;

    public AuditLogger(AppDbContext db, IHttpContextAccessor http)
    {
        _db = db; _http = http;
    }

    public async Task LogAsync(string action, string entity, string entityId,
        object? oldValues, object? newValues, string? userId = null, string? userName = null)
    {
        var opts = new JsonSerializerOptions { WriteIndented = false };
        _db.AuditLogs.Add(new AuditLog
        {
            Action = action,
            EntityName = entity,
            EntityId = entityId,
            OldValuesJson = oldValues is null ? null : JsonSerializer.Serialize(oldValues, opts),
            NewValuesJson = newValues is null ? null : JsonSerializer.Serialize(newValues, opts),
            UserId = userId,
            UserName = userName ?? _http.HttpContext?.User?.Identity?.Name ?? "system",
            IpAddress = _http.HttpContext?.Connection?.RemoteIpAddress?.ToString(),
            Timestamp = DateTime.UtcNow
        });
        await _db.SaveChangesAsync();
    }

    public Task LogProductChangeAsync(int productId, object oldV, object newV, string? userId = null, string? userName = null)
        => LogAsync("Update", "Product", productId.ToString(), oldV, newV, userId, userName);

    public Task LogStatusChangeAsync(string entity, string entityId, string oldStatus, string newStatus, string? userId = null, string? userName = null)
        => LogAsync("StatusChange", entity, entityId, new { Status = oldStatus }, new { Status = newStatus }, userId, userName);
}
