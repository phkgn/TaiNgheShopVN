using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Models;

namespace TaiNgheVN.Core.Interfaces;

/// <summary>
/// Payment gateway abstraction — swap implementations via DI
/// (MockPaymentService → MomoPaymentService, VnPayService, etc.).
/// </summary>
public interface IPaymentGateway
{
    Task<PaymentResult> ProcessPayment(Order order);
}
