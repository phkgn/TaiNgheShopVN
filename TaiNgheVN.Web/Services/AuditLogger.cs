using System.Text.Json;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;

namespace TaiNgheVN.Web.Services;

/// <summary>
/// Ghi nhật ký kiểm toán tập trung.
/// Chỉ thêm <see cref="AuditLog"/> vào change tracker của <see cref="AppDbContext"/> dùng chung
/// (không tự gọi SaveChanges) để call-site lưu audit nguyên tử cùng nghiệp vụ trong cùng
/// SaveChanges/transaction. Lỗi khi lưu sẽ rollback cả nghiệp vụ lẫn audit; không có orphan write sau commit.
/// </summary>
public class AuditLogger
{
    private readonly AppDbContext _db;
    private readonly IHttpContextAccessor _http;

    public AuditLogger(AppDbContext db, IHttpContextAccessor http)
    {
        _db = db; _http = http;
    }

    /// <summary>Chỉ thêm AuditLog vào DbContext hiện tại; caller phải SaveChanges/Commit cùng transaction.</summary>
    public AuditLog AddLog(string action, string entity, string entityId,
        object? oldValues, object? newValues, string? userId = null, string? userName = null)
    {
        var opts = new JsonSerializerOptions { WriteIndented = false };
        var log = new AuditLog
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
        };
        _db.AuditLogs.Add(log);
        return log;
    }

    /// <summary>
    /// Staging-only tương thích ngược: thêm audit vào DbContext, KHÔNG gọi SaveChanges.
    /// Caller phải SaveChanges/Commit trong transaction nghiệp vụ của mình.
    /// </summary>
    public Task LogAsync(string action, string entity, string entityId,
        object? oldValues, object? newValues, string? userId = null, string? userName = null)
    {
        AddLog(action, entity, entityId, oldValues, newValues, userId, userName);
        return Task.CompletedTask;
    }

    public AuditLog AddProductChange(int productId, object oldV, object newV, string? userId = null, string? userName = null)
        => AddLog("Update", "Product", productId.ToString(), oldV, newV, userId, userName);

    public AuditLog AddStatusChange(string entity, string entityId, string oldStatus, string newStatus, string? userId = null, string? userName = null)
        => AddLog("StatusChange", entity, entityId, new { Status = oldStatus }, new { Status = newStatus }, userId, userName);
}
