using System.Collections.Concurrent;
using System.Text.Json;
using Amazon.Lambda.SQSEvents;
using Orders.Api;

namespace Orders.Tests;

public class OrderEventTests
{
    private static readonly OrderCreated Message = OrderEvents.Create(new string('a', 64));
    private static string Body => JsonSerializer.Serialize(Message, OrderEvents.JsonOptions);
    private static SQSEvent.SQSMessage Record(string id, string body) => new() { MessageId = id, Body = body };
    private static SQSEvent Batch(params SQSEvent.SQSMessage[] records) => new() { Records = records.ToList() };

    [Fact]
    public async Task DuplicateDeliveriesHaveOneEffect()
    {
        var projection = new MemoryProjection();
        var consumer = new OrderConsumer(projection);
        var result = await consumer.Handler(Batch(Record("one", Body), Record("two", Body)));
        Assert.Empty(result.BatchItemFailures);
        Assert.Single(projection.Effects);
        Assert.DoesNotContain("customerName", Body);
        Assert.DoesNotContain("product", Body);
        Assert.Equal($"OrderCreated:{Message.OrderId}", Message.EventId);
    }

    [Fact]
    public async Task TransientFailureIsRetriedWithoutRepeatingSuccessfulRecords()
    {
        var projection = new MemoryProjection { FailuresRemaining = 1 };
        var consumer = new OrderConsumer(projection);
        var other = JsonSerializer.Serialize(OrderEvents.Create(new string('b', 64)), OrderEvents.JsonOptions);
        var first = await consumer.Handler(Batch(Record("retry", Body), Record("success", other)));
        Assert.Equal(new[] { "retry" }, first.BatchItemFailures.Select(f => f.ItemIdentifier));
        var retry = await consumer.Handler(Batch(Record("retry", Body)));
        Assert.Empty(retry.BatchItemFailures);
        Assert.Equal(2, projection.Effects.Count);
    }

    [Fact]
    public async Task PoisonMessageRemainsFailedThroughConfiguredReceiveLimit()
    {
        var consumer = new OrderConsumer(new MemoryProjection());
        var poison = Record("poison", """{"eventId":"invalid","orderId":"bad","type":"OrderCreated"}""");
        for (var receive = 1; receive <= 3; receive++)
        {
            var result = await consumer.Handler(Batch(poison));
            Assert.Equal("poison", Assert.Single(result.BatchItemFailures).ItemIdentifier);
        }
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{")]
    [InlineData("""{"eventId":"x","orderId":"x","type":"OrderCreated","customerName":"person"}""")]
    public async Task RejectsMalformedMessages(string body)
    {
        var result = await new OrderConsumer(new MemoryProjection()).Handler(Batch(Record("bad", body)));
        Assert.Equal("bad", Assert.Single(result.BatchItemFailures).ItemIdentifier);
    }

    private sealed class MemoryProjection : IOrderProjection
    {
        public readonly ConcurrentDictionary<string, OrderCreated> Effects = new();
        public int FailuresRemaining;

        public Task RecordAsync(OrderCreated message)
        {
            if (FailuresRemaining > 0)
            {
                FailuresRemaining--;
                throw new InvalidOperationException("Simulated transient failure.");
            }
            Effects.TryAdd(message.EventId, message);
            return Task.CompletedTask;
        }
    }
}
