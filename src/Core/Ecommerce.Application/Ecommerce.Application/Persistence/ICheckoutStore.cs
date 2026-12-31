using Ecommerce.Domain;

namespace Ecommerce.Application.Persistence;

/// <summary>
/// Puerto de persistencia del checkout (idempotencia, reserva de stock y outbox).
/// El handler depende de este puerto; el DbContext vive solo en Infrastructure.
/// Contrato: docs/checkout-idempotencia-reserva-outbox.md (ECOM-REQ-ERR, ECOM-REQ-AVAIL).
/// </summary>
public interface ICheckoutStore
{
    /// <summary>Reclama la clave para el comprador o informa de replay/conflicto/en curso.</summary>
    Task<IdempotencyClaim> ClaimAsync(string buyerUserName, string key, string payloadHash, DateTimeOffset nowUtc, CancellationToken cancellationToken = default);

    /// <summary>Carga un pedido con items, dirección e impuestos para responder un replay.</summary>
    Task<Order?> GetOrderAsync(int orderId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Persiste pedido + items + reserva atómica de stock + outbox + cierre de
    /// idempotencia en una sola transacción. Si una línea no tiene stock, rollback
    /// completo y <see cref="Ecommerce.Application.Exceptions.InsufficientStockException"/>.
    /// </summary>
    Task PersistCheckoutAsync(CheckoutPersistRequest request, CancellationToken cancellationToken = default);

    /// <summary>Marca el intento como fallido para permitir reintento con la misma clave.</summary>
    Task MarkFailedAsync(string buyerUserName, string key, CancellationToken cancellationToken = default);

    /// <summary>Guarda los datos del intent de pago sobre el pedido ya persistido.</summary>
    Task SavePaymentIntentAsync(int orderId, string paymentIntentId, string? clientSecret, string? stripeApiKey, CancellationToken cancellationToken = default);

    /// <summary>Pago confirmado: la reserva pasa a descuento definitivo (el stock ya se descontó al reservar).</summary>
    Task ConvertReservationsAsync(int orderId, CancellationToken cancellationToken = default);

    /// <summary>Pago fallido/cancelado: libera el stock reservado del pedido.</summary>
    Task ReleaseReservationsAsync(int orderId, CancellationToken cancellationToken = default);
}

/// <summary>TTL decididos por el propietario (2026-12-23): reserva 20 min, idempotencia 24 h.</summary>
public static class CheckoutPolicy
{
    public static readonly TimeSpan ReservationTtl = TimeSpan.FromMinutes(20);
    public static readonly TimeSpan IdempotencyRetention = TimeSpan.FromHours(24);
}

public enum IdempotencyClaimStatus
{
    Claimed,
    Replay,
    PayloadConflict,
    InProgress
}

public sealed record IdempotencyClaim(IdempotencyClaimStatus Status, int? OrderId);

public sealed record CheckoutPersistRequest(
    string BuyerUserName,
    string IdempotencyKey,
    Order Order,
    IReadOnlyList<OrderItem> Items,
    ShippingOperator? ShippingOperator,
    bool IsNewOrder,
    DateTimeOffset NowUtc,
    string? OutboxEventType = null,
    string? OutboxRoutingKey = null,
    int OutboxContractVersion = 1,
    Func<int, string>? OutboxPayloadFactory = null);
