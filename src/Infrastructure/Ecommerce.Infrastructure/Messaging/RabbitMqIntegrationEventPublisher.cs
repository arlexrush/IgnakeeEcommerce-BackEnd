using System.Text;
using System.Text.Json;
using Ecommerce.Application.Contracts.Infrastructure;
using Ecommerce.Application.Models.Messaging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;

namespace Ecommerce.Infrastructure.Messaging;

public sealed class RabbitMqIntegrationEventPublisher : IIntegrationEventPublisher
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);
    private readonly RabbitMqOptions _options;
    private readonly ILogger<RabbitMqIntegrationEventPublisher> _logger;

    public RabbitMqIntegrationEventPublisher(
        IOptions<RabbitMqOptions> options,
        ILogger<RabbitMqIntegrationEventPublisher> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        _options = options.Value;
        _logger = logger;
    }

    public Task PublishAsync<TEvent>(
        TEvent integrationEvent,
        string routingKey,
        CancellationToken cancellationToken = default)
        where TEvent : class, IIntegrationEvent
    {
        ArgumentNullException.ThrowIfNull(integrationEvent);
        ArgumentException.ThrowIfNullOrWhiteSpace(routingKey);
        cancellationToken.ThrowIfCancellationRequested();

        var factory = new ConnectionFactory
        {
            HostName = _options.HostName,
            Port = _options.Port,
            UserName = _options.UserName,
            Password = _options.Password,
            VirtualHost = _options.VirtualHost,
            DispatchConsumersAsync = true,
        };

        using var connection = factory.CreateConnection();
        using var channel = connection.CreateModel();
        channel.ExchangeDeclare(_options.ExchangeName, ExchangeType.Topic, durable: true, autoDelete: false);

        var envelope = new IntegrationEventEnvelope<TEvent>(
            Guid.NewGuid(),
            integrationEvent.EventType,
            integrationEvent.ContractVersion,
            DateTimeOffset.UtcNow,
            integrationEvent);
        var body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(envelope, SerializerOptions));
        var properties = channel.CreateBasicProperties();
        properties.Persistent = true;
        properties.ContentType = "application/json";
        properties.Type = integrationEvent.EventType;

        channel.BasicPublish(
            exchange: _options.ExchangeName,
            routingKey: routingKey,
            basicProperties: properties,
            body: body);

        _logger.LogDebug(
            "Published integration event {EventType} with routing key {RoutingKey} to exchange {ExchangeName}.",
            typeof(TEvent).Name,
            routingKey,
            _options.ExchangeName);

        return Task.CompletedTask;
    }

    public Task PublishEnvelopeAsync(
        Guid messageId, string eventType, int contractVersion, string routingKey,
        string payloadJson, DateTimeOffset occurredOnUtc, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventType);
        ArgumentException.ThrowIfNullOrWhiteSpace(routingKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(payloadJson);
        cancellationToken.ThrowIfCancellationRequested();

        using var payloadDocument = JsonDocument.Parse(payloadJson);
        var envelope = new
        {
            messageId,
            eventType,
            contractVersion,
            occurredOnUtc,
            payload = payloadDocument.RootElement
        };
        var body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(envelope, SerializerOptions));
        PublishBody(body, eventType, routingKey);
        return Task.CompletedTask;
    }

    private void PublishBody(byte[] body, string eventType, string routingKey)
    {
        var factory = new ConnectionFactory
        {
            HostName = _options.HostName,
            Port = _options.Port,
            UserName = _options.UserName,
            Password = _options.Password,
            VirtualHost = _options.VirtualHost,
            DispatchConsumersAsync = true,
        };

        using var connection = factory.CreateConnection();
        using var channel = connection.CreateModel();
        channel.ExchangeDeclare(_options.ExchangeName, ExchangeType.Topic, durable: true, autoDelete: false);

        var properties = channel.CreateBasicProperties();
        properties.Persistent = true;
        properties.ContentType = "application/json";
        properties.Type = eventType;

        channel.BasicPublish(
            exchange: _options.ExchangeName,
            routingKey: routingKey,
            basicProperties: properties,
            body: body);

        _logger.LogDebug(
            "Published integration event {EventType} with routing key {RoutingKey} to exchange {ExchangeName}.",
            eventType,
            routingKey,
            _options.ExchangeName);
    }
}
