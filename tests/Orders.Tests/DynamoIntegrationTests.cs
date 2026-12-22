using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Runtime;
using Amazon.SQS;
using Amazon.SQS.Model;
using Orders.Api;

namespace Orders.Tests;

public sealed class DynamoFactAttribute : FactAttribute
{
    public DynamoFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DYNAMODB_TEST_URL")))
            Skip = "Set DYNAMODB_TEST_URL to run against DynamoDB Local.";
    }
}

public class DynamoIntegrationTests
{
    [DynamoFact]
    public async Task ConditionalWritesHandleConcurrentRetriesAndConflicts()
    {
        using var dynamo = new AmazonDynamoDBClient(
            new BasicAWSCredentials("local", "local"),
            new AmazonDynamoDBConfig { ServiceURL = Environment.GetEnvironmentVariable("DYNAMODB_TEST_URL") });
        var table = $"orders-test-{Guid.NewGuid():N}";
        var outbox = $"outbox-test-{Guid.NewGuid():N}";
        var projection = $"projection-test-{Guid.NewGuid():N}";
        foreach (var name in new[] { table, outbox, projection })
        {
            await dynamo.CreateTableAsync(new CreateTableRequest
            {
                TableName = name,
                BillingMode = BillingMode.PAY_PER_REQUEST,
                AttributeDefinitions = [new AttributeDefinition("id", ScalarAttributeType.S)],
                KeySchema = [new KeySchemaElement("id", KeyType.HASH)]
            });
        }
        try
        {
            var function = new Function(new DynamoOrderStore(dynamo, table, outbox));
            var responses = await Task.WhenAll(Enumerable.Range(0, 30)
                .Select(_ => function.Handler(FunctionTests.Request("POST"))));
            Assert.Single(responses, r => r.StatusCode == 201);
            Assert.Equal(29, responses.Count(r => r.StatusCode == 200));
            Assert.Single(responses.Select(r => r.Body).Distinct());
            Assert.Equal(409, (await function.Handler(FunctionTests.Request("POST", FunctionTests.Body.Replace("Paper stars", "Paper moons")))).StatusCode);
            var competitors = await Task.WhenAll(Enumerable.Range(0, 30)
                .Select(i => function.Handler(FunctionTests.Request("POST",
                    i % 2 == 0 ? FunctionTests.Body : FunctionTests.Body.Replace("Paper stars", "Paper moons"),
                    "competing-key"))));
            Assert.Single(competitors, r => r.StatusCode == 201);
            Assert.All(competitors, r => Assert.Contains(r.StatusCode, new[] { 200, 201, 409 }));
            Assert.Contains(competitors, r => r.StatusCode == 409);
            Assert.Single(competitors.Where(r => r.StatusCode is 200 or 201).Select(r => r.Body).Distinct());
            var broken = new Function(new DynamoOrderStore(dynamo, table, "missing-outbox"));
            Assert.Equal(500, (await broken.Handler(FunctionTests.Request("POST", key: "missing-outbox-key"))).StatusCode);
            var scan = await dynamo.ScanAsync(new ScanRequest { TableName = table, Select = Select.COUNT });
            Assert.Equal(2, scan.Count);
            var events = await dynamo.ScanAsync(new ScanRequest { TableName = outbox });
            Assert.Equal(2, events.Count);
            Assert.All(events.Items, item => Assert.Equal(new[] { "id" }, item.Keys));
            var message = OrderEvents.Create(events.Items[0]["id"].S);
            var store = new DynamoOrderProjection(dynamo, projection);
            await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => store.RecordAsync(message)));
            Assert.Equal(1, (await dynamo.ScanAsync(new ScanRequest { TableName = projection, Select = Select.COUNT })).Count);

            using var queue = new FakeQueue();
            var publisher = new OutboxPublisher(dynamo, queue, outbox, "https://example.invalid/queue");
            await Assert.ThrowsAsync<InvalidOperationException>(publisher.Handler);
            Assert.Single((await dynamo.ScanAsync(new ScanRequest { TableName = outbox })).Items);
            await publisher.Handler();
            Assert.Empty((await dynamo.ScanAsync(new ScanRequest { TableName = outbox })).Items);
            Assert.Equal(2, queue.Messages.Count);
            Assert.All(queue.Messages, body =>
            {
                var published = System.Text.Json.JsonSerializer.Deserialize<OrderCreated>(body, OrderEvents.JsonOptions);
                Assert.True(OrderEvents.IsValid(published));
                Assert.DoesNotContain("customerName", body);
            });
            await dynamo.PutItemAsync(outbox, new Dictionary<string, AttributeValue> { ["id"] = new() { S = message.OrderId } });
            using var unreliableDynamo = new DeleteFailsOnceDynamo(Environment.GetEnvironmentVariable("DYNAMODB_TEST_URL")!);
            var retryingPublisher = new OutboxPublisher(unreliableDynamo, queue, outbox, "https://example.invalid/queue");
            await Assert.ThrowsAsync<InvalidOperationException>(retryingPublisher.Handler);
            await retryingPublisher.Handler();
            Assert.Equal(queue.Messages[^2], queue.Messages[^1]);
            Assert.Empty((await dynamo.ScanAsync(new ScanRequest { TableName = outbox })).Items);
        }
        finally
        {
            foreach (var name in new[] { table, outbox, projection })
                await dynamo.DeleteTableAsync(name);
        }
    }

    private sealed class FakeQueue() : AmazonSQSClient(new BasicAWSCredentials("local", "local"),
        new AmazonSQSConfig { ServiceURL = "http://localhost:9324" })
    {
        private bool fail = true;
        public readonly List<string> Messages = [];

        public override Task<SendMessageResponse> SendMessageAsync(string queueUrl, string messageBody, CancellationToken cancellationToken = default)
        {
            if (fail)
            {
                fail = false;
                throw new InvalidOperationException("Simulated unavailable queue.");
            }
            Messages.Add(messageBody);
            return Task.FromResult(new SendMessageResponse());
        }
    }

    private sealed class DeleteFailsOnceDynamo(string endpoint) : AmazonDynamoDBClient(new BasicAWSCredentials("local", "local"),
        new AmazonDynamoDBConfig { ServiceURL = endpoint })
    {
        private bool fail = true;

        public override Task<DeleteItemResponse> DeleteItemAsync(string tableName, Dictionary<string, AttributeValue> key, CancellationToken cancellationToken = default)
        {
            if (fail)
            {
                fail = false;
                throw new InvalidOperationException("Simulated failure after send.");
            }
            return base.DeleteItemAsync(tableName, key, cancellationToken);
        }
    }
}
