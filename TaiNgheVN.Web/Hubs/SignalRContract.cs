namespace TaiNgheVN.Web.Hubs;

/// <summary>
/// Single source of truth for the SignalR wire contract shared by server hubs,
/// server controllers and browser clients.
/// Group names, the room prefix and event names are part of the client contract:
/// they must stay in sync with wwwroot/js/chat.js,
/// Areas/Admin/Views/Chat/Index.cshtml and Areas/Admin/Views/Shared/_AdminLayout.cshtml.
/// </summary>
public static class SignalRContract
{
    // Groups
    public const string AdminGroup = "Admins";
    public const string StaffGroup = "Staff";
    public const string RoomGroupPrefix = "room:";

    /// <summary>Per-customer chat group. <paramref name="userId"/> is the customer's user id.</summary>
    public static string RoomGroup(string userId) => RoomGroupPrefix + userId;

    // Server -> client events
    public const string NewOrder = "NewOrder";
    public const string NotificationsRead = "NotificationsRead";
    public const string ReceiveMessage = "ReceiveMessage";
    public const string ChatNotify = "ChatNotify";
    public const string ChatRead = "ChatRead";
}
