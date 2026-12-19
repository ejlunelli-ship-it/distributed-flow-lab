using DistributedFlowLab.Application.Abstractions;
using DistributedFlowLab.Infrastructure.Messaging.RabbitMq;

using FluentAssertions;

namespace DistributedFlowLab.Integration.Tests;

/// <summary>
/// The AMQP binding-match rules students are taught to predict (rabbitmq.md,
/// learning objective 2). Expected outcomes follow RabbitMQ's documented semantics.
/// </summary>
public sealed class AmqpRoutingTests
{
    private static readonly IReadOnlyDictionary<string, string> NoHeaders = new Dictionary<string, string>();

    private static BindingDeclaration Binding(string key, IReadOnlyDictionary<string, string>? arguments = null)
        => new("x", "q", key, arguments ?? NoHeaders);

    private static BrokerMessage Message(string routingKey, IReadOnlyDictionary<string, string>? headers = null)
        => new(Guid.NewGuid(), routingKey, headers ?? NoHeaders, 0);

    [Theory]
    [InlineData("order.created", "order.created", true)]
    [InlineData("order.*", "order.created", true)]
    [InlineData("order.*", "order.created.eu", false)] // '*' is exactly one word
    [InlineData("order.*", "order", false)]
    [InlineData("order.#", "order", true)] // '#' is zero or more words
    [InlineData("order.#", "order.created.eu", true)]
    [InlineData("#", "anything.at.all", true)]
    [InlineData("#", "", true)]
    [InlineData("*.created", "order.created", true)]
    [InlineData("*.created", "created", false)]
    [InlineData("#.eu", "order.created.eu", true)]
    [InlineData("order.#.eu", "order.eu", true)]
    [InlineData("order.#.eu", "order.created.us", false)]
    [InlineData("*", "", false)] // an empty key has zero words
    [InlineData("", "", true)]
    [InlineData("payment.*", "order.created", false)]
    public void Topic_wildcards_follow_amqp_word_semantics(string bindingKey, string routingKey, bool expected)
        => AmqpRouting.TopicMatches(bindingKey, routingKey).Should().Be(expected);

    [Fact]
    public void Direct_requires_an_exact_key_match()
    {
        AmqpRouting.Matches(ExchangeType.Direct, Binding("order.created"), Message("order.created")).Should().BeTrue();
        AmqpRouting.Matches(ExchangeType.Direct, Binding("order.*"), Message("order.created")).Should().BeFalse();
    }

    [Fact]
    public void Fanout_ignores_the_routing_key()
        => AmqpRouting.Matches(ExchangeType.Fanout, Binding("ignored"), Message("anything")).Should().BeTrue();

    [Fact]
    public void Headers_with_x_match_all_requires_every_pair()
    {
        var binding = Binding(string.Empty, new Dictionary<string, string> { ["format"] = "pdf", ["type"] = "report" });

        AmqpRouting.Matches(ExchangeType.Headers, binding,
            Message("k", new Dictionary<string, string> { ["format"] = "pdf", ["type"] = "report", ["extra"] = "1" }))
            .Should().BeTrue();
        AmqpRouting.Matches(ExchangeType.Headers, binding,
            Message("k", new Dictionary<string, string> { ["format"] = "pdf" }))
            .Should().BeFalse();
    }

    [Fact]
    public void Headers_with_x_match_any_requires_one_pair()
    {
        var binding = Binding(string.Empty, new Dictionary<string, string>
        {
            ["x-match"] = "any",
            ["format"] = "pdf",
            ["type"] = "report",
        });

        AmqpRouting.Matches(ExchangeType.Headers, binding,
            Message("k", new Dictionary<string, string> { ["type"] = "report" }))
            .Should().BeTrue();
        AmqpRouting.Matches(ExchangeType.Headers, binding,
            Message("k", new Dictionary<string, string> { ["type"] = "invoice" }))
            .Should().BeFalse();
    }

    [Fact]
    public void Headers_matching_ignores_the_routing_key()
    {
        var binding = Binding("order.created", new Dictionary<string, string> { ["format"] = "pdf" });

        AmqpRouting.Matches(ExchangeType.Headers, binding,
            Message("something.else", new Dictionary<string, string> { ["format"] = "pdf" }))
            .Should().BeTrue();
    }
}