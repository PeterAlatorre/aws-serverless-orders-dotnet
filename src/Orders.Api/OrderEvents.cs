using System.Text.Json;
using System.Text.Json.Serialization;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Lambda.SQSEvents;
using Amazon.SQS;

namespace Orders.Api;

public sealed record OrderCreated(string EventId, string OrderId, string Type);

public static class OrderEvents
{
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static OrderCreated Create(string orderId) => new($"OrderCreated:{orderId}", orderId, "OrderCreated");

    public static bool IsValid(OrderCreated? value) =>
        value is not null && value.OrderId is { Length: 64 } &&
        value.OrderId.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') &&
        value.EventId == $"OrderCreated:{value.OrderId}" && value.Type == "OrderCreated";
}

public sealed class OutboxPublisher
{
    private readonly IAmazonDynamoDB dynamo;
    private readonly IAmazonSQS sqs;
    private readonly string table;
    private readonly string queueUrl;

    public OutboxPublisher() : this(Function.CreateDynamo(), new AmazonSQSClient(),
        Environment.GetEnvironmentVariable("OUTBOX_TABLE_NAME") ?? throw new InvalidOperationException("OUTBOX_TABLE_NAME must be set."),
        Environment.GetEnvironmentVariable("QUEUE_URL") ?? throw new InvalidOperationException("QUEUE_URL must be set.")) { }

    public OutboxPublisher(IAmazonDynamoDB dynamo, IAmazonSQS sqs, string table, string queueUrl) =>
        (this.dynamo, this.sqs, this.table, this.queueUrl) = (dynamo, sqs, table, queueUrl);

    public async Task Handler()
    {
        Dictionary<string, AttributeValue>? cursor = null;
        var failed = false;
        do
        {
            var page = await dynamo.ScanAsync(new ScanRequest
            {
                TableName = table,
                ExclusiveStartKey = cursor,
                ProjectionExpression = "id"
            });
            foreach (var item in page.Items ?? [])
            {
                try
                {
                    var message = OrderEvents.Create(item["id"].S);
                    if (!OrderEvents.IsValid(message))
                        throw new InvalidOperationException("Invalid outbox item.");
                    await sqs.SendMessageAsync(queueUrl, JsonSerializer.Serialize(message, OrderEvents.JsonOptions));
                    await dynamo.DeleteItemAsync(table, new Dictionary<string, AttributeValue> { ["id"] = new() { S = message.OrderId } });
                }
                catch (Exception)
                {
                    failed = true;
                }
            }
            cursor = page.LastEvaluatedKey;
        } while (cursor is { Count: > 0 });

        if (failed)
            throw new InvalidOperationException("One or more outbox items could not be published.");
    }
}

public interface IOrderProjection
{
    Task RecordAsync(OrderCreated message);
}

public sealed class DynamoOrderProjection(IAmazonDynamoDB dynamo, string table) : IOrderProjection
{
    public async Task RecordAsync(OrderCreated message)
    {
        try
        {
            await dynamo.PutItemAsync(new PutItemRequest
            {
                TableName = table,
                ConditionExpression = "attribute_not_exists(id)",
                Item = new Dictionary<string, AttributeValue>
                {
                    ["id"] = new() { S = message.EventId },
                    ["orderId"] = new() { S = message.OrderId },
                    ["type"] = new() { S = message.Type }
                }
            });
        }
        catch (ConditionalCheckFailedException)
        {
        }
    }
}

public sealed class OrderConsumer
{
    private readonly IOrderProjection projection;

    public OrderConsumer() : this(new DynamoOrderProjection(Function.CreateDynamo(),
        Environment.GetEnvironmentVariable("PROJECTION_TABLE_NAME") ?? throw new InvalidOperationException("PROJECTION_TABLE_NAME must be set."))) { }

    public OrderConsumer(IOrderProjection projection) => this.projection = projection;

    public async Task<SQSBatchResponse> Handler(SQSEvent input)
    {
        var failures = new List<SQSBatchResponse.BatchItemFailure>();
        foreach (var record in input.Records)
        {
            try
            {
                var message = JsonSerializer.Deserialize<OrderCreated>(record.Body, OrderEvents.JsonOptions);
                if (!OrderEvents.IsValid(message))
                    throw new InvalidOperationException("Invalid order event.");
                await projection.RecordAsync(message!);
            }
            catch (Exception)
            {
                failures.Add(new SQSBatchResponse.BatchItemFailure { ItemIdentifier = record.MessageId });
            }
        }
        return new SQSBatchResponse { BatchItemFailures = failures };
    }
}
