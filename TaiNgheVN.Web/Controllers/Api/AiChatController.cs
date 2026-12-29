using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Services.Ai;

namespace TaiNgheVN.Web.Controllers.Api;

public sealed record ChatRequest(string? Message);

[ApiController]
[Route("api/ai-chat")]
public class AiChatController : ControllerBase
{
    public const int ReindexCooldownSeconds = 30;
    private static readonly TimeSpan ReindexCooldown = TimeSpan.FromSeconds(ReindexCooldownSeconds);
    private static readonly ConcurrentDictionary<string, DateTime> ReindexLastRunUtc = new(StringComparer.Ordinal);
    private static readonly object ReindexLock = new();

    private const int MaxSessionMessages = 50;

    private readonly AppDbContext _db;
    private readonly IAiRoleResolver _roleResolver;
    private readonly AgenticRagOrchestrator _orchestrator;
    private readonly VectorIndexingService _vectorIndexing;
    private readonly ILogger<AiChatController>? _logger;

    public AiChatController(
        AppDbContext db,
        IAiRoleResolver roleResolver,
        AgenticRagOrchestrator orchestrator,
        VectorIndexingService vectorIndexing,
        ILogger<AiChatController>? logger = null)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _roleResolver = roleResolver ?? throw new ArgumentNullException(nameof(roleResolver));
        _orchestrator = orchestrator ?? throw new ArgumentNullException(nameof(orchestrator));
        _vectorIndexing = vectorIndexing ?? throw new ArgumentNullException(nameof(vectorIndexing));
        _logger = logger;
    }

    [HttpGet("session")]
    public async Task<IActionResult> GetSession(CancellationToken cancellationToken = default)
    {
        if (User?.Identity?.IsAuthenticated != true)
        {
            return Ok(new
            {
                isAuthenticated = false,
                effectiveRole = (string?)null,
                roleLabel = "Khách",
                suggestions = Array.Empty<string>(),
                messages = Array.Empty<object>(),
                canReindex = false
            });
        }

        var resolution = await ResolveRoleAsync(cancellationToken);
        if (!TryGetAllowedPartition(resolution, out var role, out var userId))
            return ForbiddenJson(resolution);

        var partitionRole = role.ToString();

        List<object> messages;
        try
        {
            var rows = await _db.AiChatMessages.AsNoTracking()
                .Where(m => m.UserId == userId && m.EffectiveRole == partitionRole)
                .OrderByDescending(m => m.Id)
                .Take(MaxSessionMessages)
                .ToListAsync(cancellationToken);
            rows.Reverse();

            messages = rows.Select(m => (object)new
            {
                id = m.Id,
                senderRole = m.SenderRole,
                content = m.Content,
                citations = ParseCitations(m.CitationsJson),
                createdAtUtc = m.CreatedAtUtc.AsUtc()
            }).ToList();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "AiChatController: không tải được lịch sử hội thoại.");
            return StatusCode(StatusCodes.Status500InternalServerError, new
            {
                success = false,
                message = "Đã xảy ra lỗi hệ thống. Vui lòng thử lại sau."
            });
        }

        return Ok(new
        {
            isAuthenticated = true,
            effectiveRole = partitionRole,
            roleLabel = RoleLabel(role),
            suggestions = GetSuggestions(role),
            messages,
            canReindex = role == AiEffectiveRole.Admin
        });
    }

    [HttpPost("messages")]
    [Authorize]
    [ValidateAntiForgeryToken]
    // ASP.NET Core chỉ cho phép một EnableRateLimitingAttribute/endpoint; policy "ai-chat" kết hợp
    // cả giới hạn 20 lượt/phút lẫn giới hạn 2 request đồng thời (policy "ai-chat-concurrency" vẫn được đăng ký riêng).
    [EnableRateLimiting("ai-chat")]
    public async Task<IActionResult> PostMessage(
        [FromBody] ChatRequest? request,
        CancellationToken cancellationToken = default)
    {
        var rawMessage = request?.Message;
        if (string.IsNullOrWhiteSpace(rawMessage))
        {
            return BadRequest(new
            {
                success = false,
                message = "Vui lòng nhập nội dung câu hỏi."
            });
        }

        var message = rawMessage.Trim();
        if (message.Length > AiChatMessage.ContentMaxLength)
        {
            return BadRequest(new
            {
                success = false,
                message = $"Nội dung câu hỏi tối đa {AiChatMessage.ContentMaxLength} ký tự."
            });
        }

        var resolution = await ResolveRoleAsync(cancellationToken);
        if (!TryGetAllowedPartition(resolution, out var role, out var userId))
            return ForbiddenJson(resolution);

        var partitionRole = role.ToString();

        IReadOnlyList<AiHistoryMessage> history;
        try
        {
            var recentRows = await _db.AiChatMessages.AsNoTracking()
                .Where(m => m.UserId == userId && m.EffectiveRole == partitionRole)
                .OrderByDescending(m => m.Id)
                .Take(AgenticRagOrchestrator.MaxHistoryMessages)
                .Select(m => new { m.SenderRole, m.Content })
                .ToListAsync(cancellationToken);
            recentRows.Reverse();

            var historyList = new List<AiHistoryMessage>(recentRows.Count);
            foreach (var row in recentRows)
            {
                var senderRole = (row.SenderRole ?? string.Empty).Trim().ToLowerInvariant();
                if (senderRole != "user" && senderRole != "assistant")
                    continue;
                if (string.IsNullOrWhiteSpace(row.Content))
                    continue;
                historyList.Add(new AiHistoryMessage(senderRole, row.Content));
            }

            history = historyList;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "AiChatController: không tải được lịch sử hội thoại.");
            return StatusCode(StatusCodes.Status500InternalServerError, new
            {
                success = false,
                message = "Đã xảy ra lỗi hệ thống. Vui lòng thử lại sau."
            });
        }

        AgenticRagResult result;
        try
        {
            result = await _orchestrator.RunAsync(
                new AgenticRagRequest(userId, role, message, history),
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "AiChatController: orchestrator xử lý câu hỏi thất bại.");
            return StatusCode(StatusCodes.Status500InternalServerError, new
            {
                success = false,
                message = "Đã xảy ra lỗi hệ thống. Vui lòng thử lại sau."
            });
        }

        var answer = string.IsNullOrWhiteSpace(result.Message)
            ? "Xin lỗi, tôi chưa có câu trả lời phù hợp."
            : result.Message;

        var now = DateTime.UtcNow;
        var userEntity = new AiChatMessage
        {
            UserId = userId,
            EffectiveRole = partitionRole,
            SenderRole = "user",
            Content = TruncateForStorage(message, AiChatMessage.ContentMaxLength),
            CitationsJson = null,
            CreatedAtUtc = now
        };
        var assistantEntity = new AiChatMessage
        {
            UserId = userId,
            EffectiveRole = partitionRole,
            SenderRole = "assistant",
            Content = TruncateForStorage(answer, AiChatMessage.ContentMaxLength),
            CitationsJson = SerializeCitationsWithinLimit(result.Citations, AiChatMessage.CitationsJsonMaxLength),
            CreatedAtUtc = DateTime.UtcNow
        };

        try
        {
            _db.AiChatMessages.AddRange(userEntity, assistantEntity);
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "AiChatController: không lưu được lịch sử hội thoại.");
            return StatusCode(StatusCodes.Status500InternalServerError, new
            {
                success = false,
                message = "Đã xảy ra lỗi hệ thống. Vui lòng thử lại sau."
            });
        }

        return Ok(new
        {
            success = true,
            message = answer,
            answer,
            citations = result.Citations,
            productCards = result.ProductCards,
            toolsUsed = result.ToolsUsed,
            effectiveRole = partitionRole,
            createdAtUtc = assistantEntity.CreatedAtUtc.AsUtc()
        });
    }

    [HttpPost("messages/stream")]
    [Authorize]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("ai-chat")]
    public async Task PostMessageStream(
        [FromBody] ChatRequest? request,
        CancellationToken cancellationToken = default)
    {
        var rawMessage = request?.Message;
        if (string.IsNullOrWhiteSpace(rawMessage))
        {
            Response.StatusCode = StatusCodes.Status400BadRequest;
            await Response.WriteAsJsonAsync(new { success = false, message = "Vui lòng nhập nội dung câu hỏi." }, cancellationToken);
            return;
        }

        var message = rawMessage.Trim();
        if (message.Length > AiChatMessage.ContentMaxLength)
        {
            Response.StatusCode = StatusCodes.Status400BadRequest;
            await Response.WriteAsJsonAsync(new { success = false, message = $"Nội dung câu hỏi tối đa {AiChatMessage.ContentMaxLength} ký tự." }, cancellationToken);
            return;
        }

        var resolution = await ResolveRoleAsync(cancellationToken);
        if (!TryGetAllowedPartition(resolution, out var role, out var userId))
        {
            Response.StatusCode = StatusCodes.Status403Forbidden;
            await Response.WriteAsJsonAsync(new { success = false, message = resolution.ErrorMessage ?? "Không có quyền truy cập." }, cancellationToken);
            return;
        }

        var partitionRole = role.ToString();

        Response.StatusCode = StatusCodes.Status200OK;
        Response.Headers.ContentType = "text/event-stream; charset=utf-8";
        Response.Headers.CacheControl = "no-cache";
        Response.Headers["X-Accel-Buffering"] = "no";

        static async Task WriteSseEventAsync(HttpResponse response, object payload, CancellationToken ct)
        {
            var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase
            });
            await response.WriteAsync("data: " + json + "\n\n", ct);
            await response.Body.FlushAsync(ct);
        }

        await WriteSseEventAsync(Response, new { type = "status", text = "Đang tra cứu dữ liệu..." }, cancellationToken);

        IReadOnlyList<AiHistoryMessage> history;
        try
        {
            var recentRows = await _db.AiChatMessages.AsNoTracking()
                .Where(m => m.UserId == userId && m.EffectiveRole == partitionRole)
                .OrderByDescending(m => m.Id)
                .Take(AgenticRagOrchestrator.MaxHistoryMessages)
                .Select(m => new { m.SenderRole, m.Content })
                .ToListAsync(cancellationToken);
            recentRows.Reverse();

            var historyList = new List<AiHistoryMessage>(recentRows.Count);
            foreach (var row in recentRows)
            {
                var senderRole = (row.SenderRole ?? string.Empty).Trim().ToLowerInvariant();
                if ((senderRole == "user" || senderRole == "assistant") && !string.IsNullOrWhiteSpace(row.Content))
                    historyList.Add(new AiHistoryMessage(senderRole, row.Content));
            }
            history = historyList;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "AiChatController: không tải được lịch sử hội thoại (stream).");
            await WriteSseEventAsync(Response, new { type = "error", message = "Đã xảy ra lỗi hệ thống. Vui lòng thử lại sau." }, cancellationToken);
            return;
        }

        AgenticRagResult result;
        var streamedDirectly = false;
        try
        {
            result = await _orchestrator.RunStreamAsync(
                new AgenticRagRequest(userId, role, message, history),
                onStatus: statusText => WriteSseEventAsync(Response, new { type = "status", text = statusText }, cancellationToken),
                onContentDelta: async token =>
                {
                    streamedDirectly = true;
                    await WriteSseEventAsync(Response, new { type = "delta", text = token }, cancellationToken);
                },
                cancellationToken,
                onStreamReset: async () =>
                {
                    streamedDirectly = false;
                    await WriteSseEventAsync(Response, new { type = "reset" }, cancellationToken);
                });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "AiChatController: orchestrator xử lý câu hỏi thất bại (stream).");
            await WriteSseEventAsync(Response, new { type = "error", message = "Đã xảy ra lỗi hệ thống. Vui lòng thử lại sau." }, cancellationToken);
            return;
        }

        var answer = string.IsNullOrWhiteSpace(result.Message)
            ? "Xin lỗi, tôi chưa có câu trả lời phù hợp."
            : result.Message;

        var now = DateTime.UtcNow;
        var userEntity = new AiChatMessage
        {
            UserId = userId,
            EffectiveRole = partitionRole,
            SenderRole = "user",
            Content = TruncateForStorage(message, AiChatMessage.ContentMaxLength),
            CitationsJson = null,
            CreatedAtUtc = now
        };
        var assistantEntity = new AiChatMessage
        {
            UserId = userId,
            EffectiveRole = partitionRole,
            SenderRole = "assistant",
            Content = TruncateForStorage(answer, AiChatMessage.ContentMaxLength),
            CitationsJson = SerializeCitationsWithinLimit(result.Citations, AiChatMessage.CitationsJsonMaxLength),
            CreatedAtUtc = DateTime.UtcNow
        };

        try
        {
            _db.AiChatMessages.AddRange(userEntity, assistantEntity);
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "AiChatController: không lưu được lịch sử hội thoại (stream).");
            await WriteSseEventAsync(Response, new { type = "error", message = "Đã xảy ra lỗi hệ thống. Vui lòng thử lại sau." }, cancellationToken);
            return;
        }

        // If the provider did not stream deltas directly (e.g. fallback message or non-streaming fake), emit token chunks cleanly.
        if (!streamedDirectly)
        {
            foreach (var token in SplitStreamTokens(answer))
            {
                cancellationToken.ThrowIfCancellationRequested();
                await WriteSseEventAsync(Response, new { type = "delta", text = token }, cancellationToken);
                await Task.Delay(12, cancellationToken);
            }
        }

        await WriteSseEventAsync(Response, new
        {
            type = "done",
            success = true,
            message = answer,
            answer,
            citations = result.Citations,
            productCards = result.ProductCards,
            toolsUsed = result.ToolsUsed,
            effectiveRole = partitionRole,
            createdAtUtc = assistantEntity.CreatedAtUtc.AsUtc()
        }, cancellationToken);
    }

    private static IEnumerable<string> SplitStreamTokens(string text)
    {
        if (string.IsNullOrEmpty(text))
            yield break;

        var i = 0;
        var len = text.Length;
        while (i < len)
        {
            var start = i;
            if (text[i] == '\n')
            {
                i++;
                yield return "\n";
                continue;
            }

            // Group up to 1–2 short words or ~6–12 chars per token chunk for crisp, fluid streaming.
            var chunkEnd = Math.Min(len, start + 10);
            while (i < chunkEnd && text[i] != '\n')
                i++;
            while (i < len && !char.IsWhiteSpace(text[i]) && (i - start) < 18)
                i++;
            while (i < len && text[i] == ' ')
                i++;

            yield return text[start..i];
        }
    }

    [HttpDelete("messages")]
    [Authorize]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteMessages(CancellationToken cancellationToken = default)
    {
        var resolution = await ResolveRoleAsync(cancellationToken);
        if (!TryGetAllowedPartition(resolution, out var role, out var userId))
            return ForbiddenJson(resolution);

        var partitionRole = role.ToString();

        try
        {
            var partition = _db.AiChatMessages
                .Where(m => m.UserId == userId && m.EffectiveRole == partitionRole);

            int deleted;
            if (_db.Database.IsRelational())
            {
                deleted = await partition.ExecuteDeleteAsync(cancellationToken);
            }
            else
            {
                var rows = await partition.ToListAsync(cancellationToken);
                _db.AiChatMessages.RemoveRange(rows);
                await _db.SaveChangesAsync(cancellationToken);
                deleted = rows.Count;
            }

            return Ok(new { success = true, deleted });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "AiChatController: không xóa được lịch sử hội thoại.");
            return StatusCode(StatusCodes.Status500InternalServerError, new
            {
                success = false,
                message = "Đã xảy ra lỗi hệ thống. Vui lòng thử lại sau."
            });
        }
    }

    [HttpPost("admin/reindex")]
    [Authorize(Roles = "Admin")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Reindex(CancellationToken cancellationToken = default)
    {
        var resolution = await ResolveRoleAsync(cancellationToken);
        if (!TryGetAllowedPartition(resolution, out var role, out var adminId)
            || role != AiEffectiveRole.Admin)
        {
            return ForbiddenJson(resolution);
        }

        var now = DateTime.UtcNow;
        lock (ReindexLock)
        {
            if (ReindexLastRunUtc.TryGetValue(adminId, out var lastRun))
            {
                var elapsed = now - lastRun;
                if (elapsed < ReindexCooldown)
                {
                    var remainingSeconds = (int)Math.Ceiling((ReindexCooldown - elapsed).TotalSeconds);
                    if (remainingSeconds < 1)
                        remainingSeconds = 1;

                    return StatusCode(StatusCodes.Status429TooManyRequests, new
                    {
                        success = false,
                        message = $"Vui lòng chờ {remainingSeconds} giây trước khi đồng bộ lại."
                    });
                }
            }

            ReindexLastRunUtc[adminId] = now;
        }

        try
        {
            var jobCount = await _vectorIndexing.EnqueueFullReindexAsync(cancellationToken);
            return Ok(new { success = true, jobCount });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            ReleaseReindexReservation(adminId, now);
            throw;
        }
        catch (Exception ex)
        {
            ReleaseReindexReservation(adminId, now);
            _logger?.LogError(ex, "AiChatController: đồng bộ lại vector thất bại.");
            return StatusCode(StatusCodes.Status500InternalServerError, new
            {
                success = false,
                message = "Không thể đồng bộ lại dữ liệu AI. Vui lòng thử lại sau."
            });
        }
    }

    private static void ReleaseReindexReservation(string adminId, DateTime reservedAt)
    {
        lock (ReindexLock)
        {
            if (ReindexLastRunUtc.TryGetValue(adminId, out var current) && current == reservedAt)
                ReindexLastRunUtc.TryRemove(adminId, out _);
        }
    }

    private async Task<AiRoleResolution> ResolveRoleAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await _roleResolver.ResolveAsync(User, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "AiChatController: lỗi không mong đợi khi xác minh quyền.");
            return new AiRoleResolution(false, null, null, "Không thể xác minh quyền sử dụng trợ lý AI.");
        }
    }

    private static bool TryGetAllowedPartition(
        AiRoleResolution? resolution,
        out AiEffectiveRole role,
        out string userId)
    {
        role = default;
        userId = string.Empty;
        if (resolution is null
            || !resolution.IsAllowed
            || resolution.Role is null
            || string.IsNullOrWhiteSpace(resolution.UserId))
        {
            return false;
        }

        role = resolution.Role.Value;
        userId = resolution.UserId!.Trim();
        return true;
    }

    private IActionResult ForbiddenJson(AiRoleResolution? resolution)
        => StatusCode(StatusCodes.Status403Forbidden, new
        {
            success = false,
            message = string.IsNullOrWhiteSpace(resolution?.ErrorMessage)
                ? "Bạn không có quyền sử dụng trợ lý AI."
                : resolution!.ErrorMessage
        });

    private static string RoleLabel(AiEffectiveRole role) => role switch
    {
        AiEffectiveRole.Admin => "Quản trị viên",
        AiEffectiveRole.Manager => "Quản lý",
        _ => "Khách hàng"
    };

    private static string[] GetSuggestions(AiEffectiveRole role) => role switch
    {
        AiEffectiveRole.Admin => new[]
        {
            "Doanh thu tháng này của shop là bao nhiêu?",
            "Top sản phẩm bán chạy nhất hiện nay?",
            "Xem nhật ký hoạt động gần đây của hệ thống?",
            "Trạng thái hệ thống AI và hàng đợi đồng bộ vector thế nào?"
        },
        AiEffectiveRole.Manager => new[]
        {
            "Có bao nhiêu đơn hàng đang chờ xử lý?",
            "Sản phẩm nào sắp hết hàng cần nhập thêm?",
            "Có yêu cầu đổi trả nào đang chờ duyệt?",
            "Có đánh giá nào đang chờ kiểm duyệt?"
        },
        _ => new[]
        {
            "Tai nghe chống ồn tốt nhất dưới 5 triệu?",
            "Chính sách đổi trả của shop trong bao nhiêu ngày?",
            "Đơn hàng gần đây của tôi đang ở trạng thái nào?",
            "Tôi có bao nhiêu điểm thành viên và mã giảm giá nào?"
        }
    };

    private static IReadOnlyList<AiCitation> ParseCitations(string? citationsJson)
    {
        if (string.IsNullOrWhiteSpace(citationsJson))
            return Array.Empty<AiCitation>();

        try
        {
            var parsed = JsonSerializer.Deserialize<List<AiCitation?>>(citationsJson, AiToolJson.Options);
            if (parsed is null)
                return Array.Empty<AiCitation>();

            return parsed.Where(c => c is not null).Select(c => c!).ToArray();
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            return Array.Empty<AiCitation>();
        }
    }

    private static string SerializeCitationsWithinLimit(IReadOnlyList<AiCitation>? citations, int maxLength)
    {
        var list = citations is null
            ? new List<AiCitation>()
            : citations.Where(c => c is not null).ToList();

        while (list.Count > 0)
        {
            var json = JsonSerializer.Serialize(list, AiToolJson.Options);
            if (json.Length <= maxLength)
                return json;

            list.RemoveAt(list.Count - 1);
        }

        return "[]";
    }

    private static string TruncateForStorage(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value) || maxLength <= 0)
            return string.Empty;

        if (value.Length <= maxLength)
            return value;

        var length = maxLength;
        if (char.IsHighSurrogate(value[length - 1]))
            length--;

        return length <= 0 ? string.Empty : value[..length];
    }
}
