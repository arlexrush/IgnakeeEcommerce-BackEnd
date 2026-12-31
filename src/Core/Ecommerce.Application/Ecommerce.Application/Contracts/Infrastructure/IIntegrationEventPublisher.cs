using Ecommerce.Application.Models.Messaging;

namespace Ecommerce.Application.Contracts.Infrastructure;

public interface IIntegrationEventPublisher
{
    Task PublishAsync<TEvent>(TEvent integrationEvent, string routingKey, CancellationToken cancellationToken = default)
        where TEvent : class, IIntegrationEvent;

    /// <summary>
    /// Publica un payload ya serializado conservando el MessageId dado.
    /// Lo usa el dispatcher del outbox: el ID estable entre reintentos permite
    /// al consumidor deduplicar (idempotencia por ID de mensaje).
    /// </summary>
    Task PublishEnvelopeAsync(
        Guid messageId, string eventType, int contractVersion, string routingKey,
        string payloadJson, DateTimeOffset occurredOnUtc, CancellationToken cancellationToken = default);
}
