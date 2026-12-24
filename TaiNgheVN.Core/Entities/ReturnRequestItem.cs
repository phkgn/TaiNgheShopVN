namespace TaiNgheVN.Core.Entities;

/// <summary>
/// Normalized line item belonging to a <see cref="ReturnRequest"/> (replaces ReturnRequest.ItemsJson).
/// </summary>
public class ReturnRequestItem
{
    public int Id { get; set; }

    public int ReturnRequestId { get; set; }
    public ReturnRequest? ReturnRequest { get; set; }

    public int OrderItemId { get; set; }
    public OrderItem? OrderItem { get; set; }

    public int Quantity { get; set; }
}
