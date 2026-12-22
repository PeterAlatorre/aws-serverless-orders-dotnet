using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Runtime;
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
        await dynamo.CreateTableAsync(new CreateTableRequest
        {
            TableName = table,
            BillingMode = BillingMode.PAY_PER_REQUEST,
            AttributeDefinitions = [new AttributeDefinition("id", ScalarAttributeType.S)],
            KeySchema = [new KeySchemaElement("id", KeyType.HASH)]
        });
        try
        {
            var function = new Function(new DynamoOrderStore(dynamo, table));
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
            var scan = await dynamo.ScanAsync(new ScanRequest { TableName = table, Select = Select.COUNT });
            Assert.Equal(2, scan.Count);
        }
        finally
        {
            await dynamo.DeleteTableAsync(table);
        }
    }
}
