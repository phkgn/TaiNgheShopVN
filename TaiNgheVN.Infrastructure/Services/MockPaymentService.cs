using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Core.Models;

namespace TaiNgheVN.Infrastructure.Services;

/// <summary>
/// Mock payment gateway for local development.
/// Always succeeds with a fake transaction ID after a simulated network delay.
/// </summary>
public class MockPaymentService : IPaymentGateway
{
    public async Task<PaymentResult> ProcessPayment(Order order)
    {
        // Simulate network round-trip to a real payment provider
        await Task.Delay(1_000);

        var transactionId = $"MOCK-{DateTime.UtcNow:yyyyMMddHHmmss}-{Random.Shared.Next(10000, 99999)}";

        return PaymentResult.Success(
            transactionId,
            $"[Mock] Payment of {order.Total:N0} VND approved.");
    }
}
