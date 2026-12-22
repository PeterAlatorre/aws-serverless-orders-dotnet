using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Amazon.Lambda.APIGatewayEvents;
using Orders.Api;

namespace Orders.Tests;

public class FunctionTests
{
    internal const string Body = """{"customerName":"Fictional Customer","product":"Paper stars","quantity":2}""";
    private readonly Function function = new(new MemoryStore());

    internal static APIGatewayHttpApiV2ProxyRequest Request(string method, string body = Body, string? key = "test-key", string? id = null) => new()
    {
        RawPath = id is null ? "/orders" : $"/orders/{id}",
        Headers = key is null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["idempotency-key"] = key },
        Body = body,
        PathParameters = id is null ? null : new Dictionary<string, string> { ["id"] = id },
        RequestContext = new() { Http = new() { Method = method } }
    };

    [Fact]
    public async Task CreateReplayConflictAndGet()
    {
        var created = await function.Handler(Request("POST"));
        var replay = await function.Handler(Request("POST", """{"quantity":2,"product":"Paper stars","customerName":"Fictional Customer"}"""));
        var conflict = await function.Handler(Request("POST", Body.Replace("Paper stars", "Paper moons")));
        var order = JsonSerializer.Deserialize<Order>(created.Body, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var fetched = await function.Handler(Request("GET", id: order.Id));

        Assert.Equal(201, created.StatusCode);
        Assert.Equal(200, replay.StatusCode);
        Assert.Equal(created.Body, replay.Body);
        Assert.Equal(409, conflict.StatusCode);
        Assert.Equal(200, fetched.StatusCode);
        Assert.Equal(created.Body, fetched.Body);
        Assert.Equal(404, (await function.Handler(Request("GET", id: new string('a', 64)))).StatusCode);
        Assert.Equal(400, (await function.Handler(Request("GET", id: "invalid"))).StatusCode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("two,keys")]
    [InlineData("has space")]
    public async Task RejectsInvalidKey(string? key) =>
        Assert.Equal(400, (await function.Handler(Request("POST", key: key))).StatusCode);

    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("{")]
    [InlineData("""{"customerName":" ","product":"x","quantity":1}""")]
    [InlineData("""{"customerName":"x","product":"x","quantity":0}""")]
    [InlineData("""{"customerName":"x","product":"x","quantity":1001}""")]
    [InlineData("""{"customerName":"x","product":"x","quantity":1,"extra":true}""")]
    public async Task RejectsInvalidBody(string body) =>
        Assert.Equal(400, (await function.Handler(Request("POST", body))).StatusCode);

    [Fact]
    public async Task ChecksUtf8AndBase64Size()
    {
        Assert.Equal(413, (await function.Handler(Request("POST", new string('é', 8193)))).StatusCode);
        var request = Request("POST", Convert.ToBase64String(Encoding.UTF8.GetBytes(Body)));
        request.IsBase64Encoded = true;
        Assert.Equal(201, (await function.Handler(request)).StatusCode);
        request.Body = "not-base64";
        Assert.Equal(400, (await function.Handler(request)).StatusCode);
    }

    [Fact]
    public async Task ConcurrentReplaysReturnOneOriginal()
    {
        var responses = await Task.WhenAll(Enumerable.Range(0, 40).Select(_ => function.Handler(Request("POST"))));
        Assert.Single(responses, r => r.StatusCode == 201);
        Assert.Equal(39, responses.Count(r => r.StatusCode == 200));
        Assert.Single(responses.Select(r => r.Body).Distinct());
    }

    private sealed class MemoryStore : IOrderStore
    {
        private readonly ConcurrentDictionary<string, Order> orders = new();
        public Task<bool> TryCreateAsync(Order order) => Task.FromResult(orders.TryAdd(order.Id, order));
        public Task<Order?> GetAsync(string id) => Task.FromResult(orders.GetValueOrDefault(id));
    }
}
