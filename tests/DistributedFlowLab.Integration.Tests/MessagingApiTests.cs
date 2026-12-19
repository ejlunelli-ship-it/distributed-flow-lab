using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

using DistributedFlowLab.Domain.Events;

using FluentAssertions;

using Microsoft.AspNetCore.Mvc.Testing;

namespace DistributedFlowLab.Integration.Tests;

/// <summary>
/// End-to-end over the public REST contract: a RabbitMQ scenario authored as JSON
/// (exactly as the editor sends it) runs on the hosted engine and its timeline
/// carries the full messaging chain — proving config survives deserialization
/// and that the composition root wires the broker and behaviors.
/// </summary>
public sealed class MessagingApiTests : IClassFixture<WebApplicationFactory<Program>>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _client;

    public MessagingApiTests(WebApplicationFactory<Program> factory) => _client = factory.CreateClient();

    private sealed record CreatedDto(Guid Id);

    private sealed record SimulationResponse(Guid Id, string Status, int CurrentTick);

    private sealed record EventResponse(
        long Sequence, int Tick, string Type, string SourceNodeId, string? TargetNodeId,
        Guid CorrelationId, Dictionary<string, JsonElement> Payload);

    private sealed record EventsPageResponse(List<EventResponse> Events);

    [Fact]
    public async Task Rabbitmq_scenario_authored_over_rest_produces_the_full_messaging_chain()
    {
        var scenario = await _client.PostAsJsonAsync("/api/v1/scenarios", new
        {
            name = "Order pipeline",
            description = "Producer → topic exchange → queue → consumer",
            conceptTag = "RabbitMQ",
            nodes = new object[]
            {
                new { id = "producer", type = "Producer", label = "Order API", position = new { x = 0, y = 0 },
                    config = new { publishRatePerTick = 1, routingKey = "order.created" } },
                new { id = "exchange", type = "Exchange", label = "orders.x", position = new { x = 200, y = 0 },
                    config = new { exchangeType = "topic" } },
                new { id = "orders", type = "Queue", label = "orders.q", position = new { x = 400, y = 0 },
                    config = new { maxLength = 1000 } },
                new { id = "consumer", type = "Consumer", label = "order-svc", position = new { x = 600, y = 0 },
                    config = new { prefetch = 10, ackMode = "manual" } },
            },
            edges = new object[]
            {
                new { id = "publish", sourceNodeId = "producer", targetNodeId = "exchange", label = "", config = new { } },
                new { id = "bind", sourceNodeId = "exchange", targetNodeId = "orders", label = "order.*", config = new { } },
                new { id = "deliver", sourceNodeId = "orders", targetNodeId = "consumer", label = "", config = new { } },
            },
        });
        scenario.StatusCode.Should().Be(HttpStatusCode.Created);
        var scenarioId = (await scenario.Content.ReadFromJsonAsync<CreatedDto>(Json))!.Id;

        var created = await _client.PostAsJsonAsync("/api/v1/simulations", new
        {
            scenarioId,
            options = new { maxTicks = 4, tickIntervalMs = 0 },
        });
        var simulationId = (await created.Content.ReadFromJsonAsync<CreatedDto>(Json))!.Id;

        (await _client.PostAsync($"/api/v1/simulations/{simulationId}/start", null))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        await PollUntilStatusAsync(simulationId, "Completed", TimeSpan.FromSeconds(10));

        var events = (await _client.GetFromJsonAsync<EventsPageResponse>(
            $"/api/v1/simulations/{simulationId}/events?fromSequence=0", Json))!.Events;

        var messageId = events.First(e => e.Type == EventTypes.MessagePublished).CorrelationId;
        var chain = events.Where(e => e.CorrelationId == messageId).ToList();

        chain.Select(e => e.Type).Should().Equal(
            EventTypes.MessagePublished,
            EventTypes.MessageRouted,
            EventTypes.MessageEnqueued,
            EventTypes.MessageDequeued,
            EventTypes.MessageReceived,
            EventTypes.MessageProcessed,
            EventTypes.AckReceived);
        chain[0].Payload["routingKey"].GetString().Should().Be("order.created");
        chain[1].Payload["binding"].GetString().Should().Be("order.*");
        chain[4].Payload["deliveryTag"].GetInt64().Should().Be(1);
    }

    private async Task PollUntilStatusAsync(Guid simulationId, string status, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            var simulation = await _client.GetFromJsonAsync<SimulationResponse>($"/api/v1/simulations/{simulationId}", Json);
            if (simulation!.Status == status)
            {
                return;
            }

            await Task.Delay(25);
        }

        throw new TimeoutException($"Simulation {simulationId} did not reach status '{status}' within {timeout}.");
    }
}