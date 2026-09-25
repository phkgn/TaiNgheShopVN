namespace TaiNgheVN.Core.Models;

/// <summary>
/// Result returned by any payment gateway implementation.
/// </summary>
public class PaymentResult
{
    public bool IsSuccess { get; set; }

    /// <summary>Gateway-assigned transaction identifier.</summary>
    public string TransactionId { get; set; } = string.Empty;

    /// <summary>Human-readable message (e.g. "Payment approved", "Insufficient funds").</summary>
    public string Message { get; set; } = string.Empty;

    // ----- Factory helpers -----

    public static PaymentResult Success(string transactionId, string message = "Payment successful.")
        => new() { IsSuccess = true, TransactionId = transactionId, Message = message };

    public static PaymentResult Failure(string message, string transactionId = "")
        => new() { IsSuccess = false, TransactionId = transactionId, Message = message };
}
