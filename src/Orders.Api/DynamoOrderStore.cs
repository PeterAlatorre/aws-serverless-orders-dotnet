using System.Globalization;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;

namespace Orders.Api;

public sealed class DynamoOrderStore(IAmazonDynamoDB dynamo, string tableName, string outboxTableName) : IOrderStore
{
    public async Task<bool> TryCreateAsync(Order order)
    {
        var request = new TransactWriteItemsRequest
        {
            TransactItems =
            [
                new() { Put = new Put
                {
                    TableName = tableName,
                    ConditionExpression = "attribute_not_exists(id)",
                    Item = new Dictionary<string, AttributeValue>
                    {
                        ["id"] = new() { S = order.Id },
                        ["customerName"] = new() { S = order.CustomerName },
                        ["product"] = new() { S = order.Product },
                        ["quantity"] = new() { N = order.Quantity.ToString(CultureInfo.InvariantCulture) },
                        ["createdAt"] = new() { S = order.CreatedAt.ToString("O", CultureInfo.InvariantCulture) }
                    }
                } },
                new() { Put = new Put
                {
                    TableName = outboxTableName,
                    ConditionExpression = "attribute_not_exists(id)",
                    Item = new Dictionary<string, AttributeValue> { ["id"] = new() { S = order.Id } }
                } }
            ]
        };

        const int maxAttempts = 3;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await dynamo.TransactWriteItemsAsync(request);
                return true;
            }
            catch (TransactionCanceledException ex) when (ex.CancellationReasons is { Count: > 0 }
                && ex.CancellationReasons[0].Code == "ConditionalCheckFailed")
            {
                return false;
            }
            catch (TransactionCanceledException ex) when (attempt < maxAttempts
                && ex.CancellationReasons?.Any(reason => reason.Code == "TransactionConflict") == true)
            {
                // Give competing writers time to commit before the next conditional write.
                await Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(15, 41) * attempt));
            }
        }
    }

    public async Task<Order?> GetAsync(string id)
    {
        var result = await dynamo.GetItemAsync(new GetItemRequest
        {
            TableName = tableName,
            Key = new Dictionary<string, AttributeValue> { ["id"] = new() { S = id } },
            ConsistentRead = true
        });
        var item = result.Item;
        return item is null || item.Count == 0 ? null : new Order(
            item["id"].S,
            item["customerName"].S,
            item["product"].S,
            int.Parse(item["quantity"].N, CultureInfo.InvariantCulture),
            DateTimeOffset.Parse(item["createdAt"].S, CultureInfo.InvariantCulture));
    }
}
