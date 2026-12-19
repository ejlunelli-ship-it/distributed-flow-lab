using DistributedFlowLab.Infrastructure.Messaging.RabbitMq;

using Microsoft.Extensions.Options;

using RabbitMQ.Client;

using Testcontainers.RabbitMq;

namespace DistributedFlowLab.Integration.Tests;

/// <summary>
/// One real RabbitMQ broker per test run (Testcontainers, testing.md §3), using the
/// same image as Docker Compose so tests exercise the broker DFL ships with.
/// Requires a running Docker engine.
/// </summary>
public sealed class RabbitMqFixture : IAsyncLifetime
{
    private const string Username = "dfl";
    private const string Password = "dfl";

    private readonly RabbitMqContainer _container = new RabbitMqBuilder("rabbitmq:3.13-management-alpine")
        .WithUsername(Username)
        .WithPassword(Password)
        .Build();

    public RabbitMqOptions Options { get; private set; } = new();

    public async Task InitializeAsync()
    {
        await _container.StartAsync();
        Options = new RabbitMqOptions
        {
            Host = _container.Hostname,
            Port = _container.GetMappedPublicPort(5672),
            Username = Username,
            Password = Password,
        };
    }

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();

    /// <summary>A fresh adapter with its own connection; the caller disposes both.</summary>
    public (RabbitMqMessageBroker Broker, RabbitMqConnectionProvider Connections) CreateBroker()
    {
        var options = Microsoft.Extensions.Options.Options.Create(Options);
        var connections = new RabbitMqConnectionProvider(options);
        return (new RabbitMqMessageBroker(connections, options), connections);
    }

    /// <summary>A raw client connection for asserting broker-side state directly.</summary>
    public Task<IConnection> ConnectAsync() => new ConnectionFactory
    {
        HostName = Options.Host,
        Port = Options.Port,
        UserName = Options.Username,
        Password = Options.Password,
    }.CreateConnectionAsync();
}

/// <summary>Shares one broker container across every RabbitMQ test class.</summary>
[CollectionDefinition(Name)]
public sealed class RabbitMqBrokerGroup : ICollectionFixture<RabbitMqFixture>
{
    public const string Name = "rabbitmq";
}