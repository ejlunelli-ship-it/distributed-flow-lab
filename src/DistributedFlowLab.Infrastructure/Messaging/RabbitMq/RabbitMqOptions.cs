namespace DistributedFlowLab.Infrastructure.Messaging.RabbitMq;

/// <summary>
/// Binds the <c>RabbitMq</c> configuration section — the same keys Docker Compose
/// already passes to the <c>api</c> container (<c>RabbitMq__Host</c>, …).
/// </summary>
public sealed class RabbitMqOptions
{
    public const string SectionName = "RabbitMq";

    public string Host { get; set; } = "localhost";

    public int Port { get; set; } = 5672;

    public string Username { get; set; } = "guest";

    public string Password { get; set; } = "guest";

    public string VirtualHost { get; set; } = "/";

    /// <summary>
    /// Safety net against leaked resources (ADR-003): the broker deletes a simulation
    /// queue left unused this long, even if teardown never ran (e.g. a crashed host).
    /// </summary>
    public int QueueExpiryMinutes { get; set; } = 60;
}