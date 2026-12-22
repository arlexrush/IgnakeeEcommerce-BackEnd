using Ecommerce.Infrastructure.Messaging;
using Ecommerce.Infrastructure.Persistence;
using Ecommerce.Messaging.Worker;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using System.Diagnostics;

var builder = WebApplication.CreateBuilder(args);

const string serviceName = "ecommerce-messaging-worker";
var otlpEndpoint = Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT");
var resourceBuilder = ResourceBuilder.CreateDefault().AddService(serviceName);

builder.Logging.ClearProviders();
builder.Logging.AddJsonConsole(options => options.IncludeScopes = true);
builder.Logging.Configure(options => options.ActivityTrackingOptions =
    ActivityTrackingOptions.SpanId |
    ActivityTrackingOptions.TraceId |
    ActivityTrackingOptions.ParentId);

if (!string.IsNullOrWhiteSpace(otlpEndpoint))
{
    builder.Logging.AddOpenTelemetry(options =>
    {
        options.SetResourceBuilder(resourceBuilder);
        options.IncludeFormattedMessage = true;
        options.IncludeScopes = true;
        options.AddOtlpExporter();
    });
}

var telemetry = builder.Services.AddOpenTelemetry()
    .ConfigureResource(resource => resource.AddService(serviceName))
    .WithMetrics(metrics => metrics
        .AddRuntimeInstrumentation()
        .AddMeter("System.Net.Http"))
    .WithTracing(tracing => tracing.AddSource(WorkerTelemetry.ActivitySourceName));

if (!string.IsNullOrWhiteSpace(otlpEndpoint))
{
    telemetry.WithMetrics(metrics => metrics.AddOtlpExporter());
    telemetry.WithTracing(tracing => tracing.AddOtlpExporter());
}

builder.Services.Configure<RabbitMqOptions>(builder.Configuration.GetSection(RabbitMqOptions.SectionName));
builder.Services.Configure<WorkerOptions>(builder.Configuration.GetSection(WorkerOptions.SectionName));
builder.Services.Configure<BehaviorWorkerOptions>(builder.Configuration.GetSection(BehaviorWorkerOptions.SectionName));
builder.Services.AddDbContext<EcommerceDbContext>(options =>
{
    var connectionString = builder.Configuration.GetConnectionString("PostgresConnection")
        ?? builder.Configuration.GetConnectionString("ConnectionString")
        ?? $"Host={builder.Configuration["POSTGRES_HOST"] ?? "localhost"};" +
           $"Port={builder.Configuration["POSTGRES_PORT"] ?? "5432"};" +
           $"Database={builder.Configuration["POSTGRES_DB"] ?? "ecommerce"};" +
           $"Username={builder.Configuration["POSTGRES_USER"] ?? "postgres"};" +
           $"Password={builder.Configuration["POSTGRES_PASSWORD"] ?? "postgres"}";

    options.UseNpgsql(connectionString, databaseOptions =>
        databaseOptions.MigrationsAssembly(typeof(EcommerceDbContext).Assembly.FullName));
});
builder.Services.AddScoped<OrderCreatedEventHandler>();
builder.Services.AddScoped<BehaviorRecordedEventHandler>();
builder.Services.AddSingleton<WorkerReadiness>();
builder.Services.AddHealthChecks()
    .AddCheck<WorkerReadinessHealthCheck>("rabbitmq-consumers", tags: ["ready"]);
builder.Services.AddHostedService<RabbitMqOrderWorker>();
builder.Services.AddHostedService<RabbitMqBehaviorWorker>();

var host = builder.Build();

await using (var scope = host.Services.CreateAsyncScope())
{
    var dbContext = scope.ServiceProvider.GetRequiredService<EcommerceDbContext>();
    await dbContext.Database.MigrateAsync();
}

host.MapHealthChecks("/health/live", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
{
    Predicate = _ => false,
}).AllowAnonymous();
host.MapHealthChecks("/health/ready", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("ready"),
}).AllowAnonymous();

await host.RunAsync();
