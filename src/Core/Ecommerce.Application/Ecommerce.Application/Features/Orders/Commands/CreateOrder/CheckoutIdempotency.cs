using System.Security.Cryptography;
using System.Text;
using Ecommerce.Application.Features.Addresses.Vms;
using Ecommerce.Application.Persistence;

namespace Ecommerce.Application.Features.Orders.Commands.CreateOrder;

/// <summary>
/// Reglas puras de idempotencia del checkout (diseño Fase 1):
/// clave por intento de compra, hash del payload y ventana de compatibilidad.
/// </summary>
public static class CheckoutIdempotency
{
    public static readonly TimeSpan Retention = CheckoutPolicy.IdempotencyRetention;
    public static readonly TimeSpan ReservationTtl = CheckoutPolicy.ReservationTtl;

    public static string ComputePayloadHash(Guid? shoppingCartId, ShippingAddressVm? address)
    {
        var canonical = string.Join('|',
            shoppingCartId?.ToString("D") ?? string.Empty,
            address?.Address ?? string.Empty,
            address?.City ?? string.Empty,
            address?.Region ?? string.Empty,
            address?.PostalCode ?? string.Empty,
            address?.Country ?? string.Empty);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    /// <summary>
    /// Ventana de compatibilidad: cliente sin cabecera Idempotency-Key.
    /// Se deriva una clave estable de comprador+carrito para que un reintento
    /// del mismo intento no duplique pedido; el handler registra el aviso.
    /// </summary>
    public static string DeriveCompatibilityKey(string buyerUserName, Guid? shoppingCartId)
    {
        var canonical = $"compat|{buyerUserName}|{shoppingCartId?.ToString("D") ?? string.Empty}";
        return "compat-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    public static bool IsValidKey(string? key) =>
        !string.IsNullOrWhiteSpace(key) && key.Length <= 200;
}
