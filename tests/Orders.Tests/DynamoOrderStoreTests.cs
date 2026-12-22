using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Runtime;
using Orders.Api;

namespace Orders.Tests;

public class DynamoOrderStoreTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RetriesTransactionConflictBeforeResolvingOrderCondition(bool createsOrder)
    {
        using var dynamo = new ConflictingDynamo(createsOrder);
        var store = new DynamoOrderStore(dynamo, "orders", "outbox");

        var order = new Order("example", "Fictional", "Paper stars", 1, DateTimeOffset.UnixEpoch);
        Assert.Equal(createsOrder, await store.TryCreateAsync(order));
        Assert.Equal(2, dynamo.Attempts);
    }

    private sealed class ConflictingDynamo(bool createsOrder) : AmazonDynamoDBClient(
        new BasicAWSCredentials("local", "local"), new AmazonDynamoDBConfig { ServiceURL = "http://127.0.0.1:8000" })
    {
        public int Attempts { get; private set; }

        public override Task<TransactWriteItemsResponse> TransactWriteItemsAsync(
            TransactWriteItemsRequest request, CancellationToken cancellationToken = default)
        {
            Attempts++;
            if (Attempts == 1)
                return Canceled("TransactionConflict");
            if (!createsOrder)
                return Canceled("ConditionalCheckFailed");
            return Task.FromResult(new TransactWriteItemsResponse());
        }

        private static Task<TransactWriteItemsResponse> Canceled(string reason) =>
            Task.FromException<TransactWriteItemsResponse>(
                new TransactionCanceledException("Simulated transaction cancellation.")
                {
                    CancellationReasons = [new CancellationReason { Code = reason }]
                });
    }
}
