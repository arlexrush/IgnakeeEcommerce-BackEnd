namespace Ecommerce.Infrastructure.Checkout;

public enum IdempotencyRecordStatus
{
    InProgress,
    Completed,
    Failed
}

/// <summary>Registro de idempotencia del checkout. Índice único (BuyerUserName, Key), retención 24 h.</summary>
public sealed class IdempotencyRecord
{
    public long Id { get; set; }
    public required string BuyerUserName { get; set; }
    public required string Key { get; set; }
    public required string PayloadHash { get; set; }
    public IdempotencyRecordStatus Status { get; set; }
    public int? OrderId { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset ExpiresAtUtc { get; set; }
}

public enum StockReservationStatus
{
    Active,
    Converted,
    Released,
    Expired
}

/// <summary>
/// Reserva de stock por línea. Al reservar se descuenta Product.Stock de forma
/// condicional y atómica; al confirmar el pago la reserva se convierte en
/// descuento definitivo sin tocar stock; al expirar (20 min) o fallar el pago
/// se devuelve el stock.
/// </summary>
public sealed class StockReservation
{
    public long Id { get; set; }
    public int OrderId { get; set; }
    public int ProductId { get; set; }
    public int Quantity { get; set; }
    public StockReservationStatus Status { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset ExpiresAtUtc { get; set; }
}

/// <summary>
/// Outbox transaccional: el evento se escribe en la misma transacción que el
/// pedido y un dispatcher lo publica a RabbitMQ con reintentos. MessageId es
/// estable entre reintentos para que el consumidor deduplique por ID.
/// </summary>
public sealed class OutboxMessage
{
    public Guid Id { get; set; }
    public required string EventType { get; set; }
    public required string RoutingKey { get; set; }
    public int ContractVersion { get; set; }
    public required string Payload { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset? PublishedAtUtc { get; set; }
    public int Attempts { get; set; }
    public string? LastError { get; set; }
}
