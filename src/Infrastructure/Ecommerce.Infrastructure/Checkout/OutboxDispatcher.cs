using Ecommerce.Application.Contracts.Infrastructure;
using Ecommerce.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Ecommerce.Infrastructure.Checkout;

/// <summary>
/// Publica mensajes del outbox a RabbitMQ. Marca publicado solo tras la
/// confirmación del publisher; si el broker falla, el mensaje queda en el
/// outbox con intentos y error para el siguiente ciclo. El MessageId es
/// estable entre reintentos: el consumidor deduplica por ID.
/// </summary>
public sealed class OutboxDispatcher
{
    private readonly EcommerceDbContext _context;
    private readonly IIntegrationEventPublisher _publisher;
    private readonly ILogger<OutboxDispatcher> _logger;

    public OutboxDispatcher(
        EcommerceDbContext context,
        IIntegrationEventPublisher publisher,
        ILogger<OutboxDispatcher> logger)
    {
        _context = context;
        _publisher = publisher;
        _logger = logger;
    }

    public async Task<int> DispatchPendingAsync(int batchSize = 50, CancellationToken cancellationToken = default)
    {
        var pending = await _context.OutboxMessages
            .Where(x => x.PublishedAtUtc == null)
            .OrderBy(x => x.CreatedAtUtc)
            .Take(batchSize)
            .ToListAsync(cancellationToken);

        var published = 0;
        foreach (var message in pending)
        {
            try
            {
                await _publisher.PublishEnvelopeAsync(
                    message.Id, message.EventType, message.ContractVersion,
                    message.RoutingKey, message.Payload, message.CreatedAtUtc, cancellationToken);
                message.PublishedAtUtc = DateTimeOffset.UtcNow;
                message.Attempts++;
                message.LastError = null;
                published++;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                message.Attempts++;
                message.LastError = ex.Message;
                _logger.LogWarning(ex,
                    "Outbox message {MessageId} ({EventType}) could not be published; attempt {Attempts}.",
                    message.Id, message.EventType, message.Attempts);
            }
            await _context.SaveChangesAsync(cancellationToken);
        }
        return published;
    }
}
