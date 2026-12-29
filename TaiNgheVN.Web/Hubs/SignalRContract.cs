namespace TaiNgheVN.Web.Hubs;

/// <summary>
/// Single source of truth for the SignalR wire contract shared by server hubs,
/// server controllers and browser clients.
/// Group names and event names are part of the client contract:
/// they must stay in sync with Areas/Admin/Views/Shared/_AdminLayout.cshtml.
/// </summary>
public static class SignalRContract
{
    // Groups
    public const string AdminGroup = "Admins";

    // Server -> client events
    public const string NewOrder = "NewOrder";
    public const string NotificationsRead = "NotificationsRead";
}
