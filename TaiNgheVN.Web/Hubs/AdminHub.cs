using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace TaiNgheVN.Web.Hubs;

/// <summary>
/// SignalR hub for real-time admin notifications (new orders, status changes).
/// Admins and Managers can connect to this hub.
/// </summary>
[Authorize(Roles = "Admin,Manager")]
public class AdminHub : Hub
{
    public override async Task OnConnectedAsync()
    {
        await Groups.AddToGroupAsync(Context.ConnectionId, SignalRContract.AdminGroup);
        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, SignalRContract.AdminGroup);
        await base.OnDisconnectedAsync(exception);
    }
}
