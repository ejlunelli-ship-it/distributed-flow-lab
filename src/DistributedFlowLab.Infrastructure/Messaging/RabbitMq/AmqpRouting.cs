using DistributedFlowLab.Application.Abstractions;

namespace DistributedFlowLab.Infrastructure.Messaging.RabbitMq;

/// <summary>
/// AMQP 0-9-1 binding-match rules as RabbitMQ implements them — the curriculum of
/// rabbitmq.md ("predict the fan-out of a routing key against a set of bindings").
/// Pure functions, so every rule is unit-testable in isolation.
/// </summary>
public static class AmqpRouting
{
    private const string MatchArgument = "x-match";

    /// <summary>Whether a binding on an exchange of <paramref name="type"/> matches the message.</summary>
    public static bool Matches(ExchangeType type, BindingDeclaration binding, BrokerMessage message) => type switch
    {
        ExchangeType.Direct => string.Equals(binding.BindingKey, message.RoutingKey, StringComparison.Ordinal),
        ExchangeType.Fanout => true,
        ExchangeType.Topic => TopicMatches(binding.BindingKey, message.RoutingKey),
        ExchangeType.Headers => HeadersMatch(binding.Arguments, message.Headers),
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Unknown exchange type."),
    };

    /// <summary>
    /// Topic match: keys are dot-separated words; <c>*</c> matches exactly one word,
    /// <c>#</c> matches zero or more words. An empty key has zero words.
    /// </summary>
    public static bool TopicMatches(string bindingKey, string routingKey)
        => MatchWords(SplitWords(bindingKey), 0, SplitWords(routingKey), 0);

    /// <summary>
    /// Headers match: binding arguments other than <c>x-*</c> are compared with the
    /// message headers. <c>x-match=all</c> (the default) requires every pair to be
    /// present and equal; <c>x-match=any</c> requires at least one.
    /// </summary>
    public static bool HeadersMatch(IReadOnlyDictionary<string, string> arguments, IReadOnlyDictionary<string, string> headers)
    {
        var matchAny = arguments.TryGetValue(MatchArgument, out var mode)
            && string.Equals(mode, "any", StringComparison.OrdinalIgnoreCase);

        var pairs = arguments.Where(a => !a.Key.StartsWith("x-", StringComparison.Ordinal));
        bool PairMatches(KeyValuePair<string, string> pair)
            => headers.TryGetValue(pair.Key, out var value) && string.Equals(value, pair.Value, StringComparison.Ordinal);

        return matchAny ? pairs.Any(PairMatches) : pairs.All(PairMatches);
    }

    private static string[] SplitWords(string key) => key.Length == 0 ? [] : key.Split('.');

    private static bool MatchWords(string[] pattern, int p, string[] words, int w)
    {
        if (p == pattern.Length)
        {
            return w == words.Length;
        }

        if (pattern[p] == "#")
        {
            // '#' consumes zero or more words: try every possible split point.
            for (var next = w; next <= words.Length; next++)
            {
                if (MatchWords(pattern, p + 1, words, next))
                {
                    return true;
                }
            }

            return false;
        }

        if (w == words.Length)
        {
            return false;
        }

        return (pattern[p] == "*" || string.Equals(pattern[p], words[w], StringComparison.Ordinal))
            && MatchWords(pattern, p + 1, words, w + 1);
    }
}