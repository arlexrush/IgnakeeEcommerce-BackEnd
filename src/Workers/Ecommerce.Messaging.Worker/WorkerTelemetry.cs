using System.Diagnostics;

namespace Ecommerce.Messaging.Worker;

public static class WorkerTelemetry
{
    public const string ActivitySourceName = "Ecommerce.Messaging.Worker";
    public static readonly ActivitySource ActivitySource = new(ActivitySourceName);
}
