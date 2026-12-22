using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Amazon.DynamoDBv2;
using Amazon.Lambda.APIGatewayEvents;
using Amazon.Lambda.Core;
using Amazon.Lambda.Serialization.SystemTextJson;

[assembly: LambdaSerializer(typeof(DefaultLambdaJsonSerializer))]

namespace Orders.Api;

public sealed class Function
{
    private const int MaxBodyBytes = 16 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private readonly IOrderStore store;

    public Function() : this(CreateStore()) { }

    public Function(IOrderStore store) => this.store = store;

    private static IOrderStore CreateStore()
    {
        var table = Environment.GetEnvironmentVariable("TABLE_NAME")
            ?? throw new InvalidOperationException("TABLE_NAME must be set.");
        var outbox = Environment.GetEnvironmentVariable("OUTBOX_TABLE_NAME")
            ?? throw new InvalidOperationException("OUTBOX_TABLE_NAME must be set.");
        return new DynamoOrderStore(CreateDynamo(), table, outbox);
    }

    internal static IAmazonDynamoDB CreateDynamo()
    {
        var endpoint = Environment.GetEnvironmentVariable("DYNAMODB_SERVICE_URL");
        return string.IsNullOrEmpty(endpoint)
            ? new AmazonDynamoDBClient()
            : new AmazonDynamoDBClient(new AmazonDynamoDBConfig { ServiceURL = endpoint });
    }

    public async Task<APIGatewayHttpApiV2ProxyResponse> Handler(APIGatewayHttpApiV2ProxyRequest request)
    {
        try
        {
            var method = request.RequestContext?.Http?.Method;
            if (method == "POST" && request.RawPath == "/orders")
                return await CreateAsync(request);
            if (method == "GET" && request.PathParameters?.TryGetValue("id", out var id) == true)
            {
                if (id.Length != 64 || id.Any(c => !((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))))
                    return Error(400, "Invalid order id.");
                var order = await store.GetAsync(id);
                return order is null ? Error(404, "Order not found.") : Response(200, order);
            }
            return Error(404, "Route not found.");
        }
        catch (Exception)
        {
            return Error(500, "Unable to process the request.");
        }
    }

    private async Task<APIGatewayHttpApiV2ProxyResponse> CreateAsync(APIGatewayHttpApiV2ProxyRequest request)
    {
        var keys = request.Headers?.Where(h => string.Equals(h.Key, "Idempotency-Key", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (keys is not { Length: 1 } || string.IsNullOrEmpty(keys[0].Value) ||
            keys[0].Value.Length > 128 || keys[0].Value.Any(c => c < 33 || c > 126 || c == ','))
            return Error(400, "A single Idempotency-Key of 1 to 128 visible ASCII characters is required.");

        if (request.Body is null)
            return Error(400, "A JSON request body is required.");
        if (request.Body.Length > (request.IsBase64Encoded ? ((MaxBodyBytes + 2) / 3) * 4 : MaxBodyBytes))
            return Error(413, "Request body exceeds 16 KiB.");

        byte[] body;
        try
        {
            body = request.IsBase64Encoded ? Convert.FromBase64String(request.Body) : Encoding.UTF8.GetBytes(request.Body);
        }
        catch (FormatException)
        {
            return Error(400, "Invalid base64 request body.");
        }
        if (body.Length > MaxBodyBytes)
            return Error(413, "Request body exceeds 16 KiB.");

        CreateOrderRequest? input;
        try
        {
            input = JsonSerializer.Deserialize<CreateOrderRequest>(body, JsonOptions);
        }
        catch (JsonException)
        {
            return Error(400, "Invalid JSON request body.");
        }
        if (input is null || string.IsNullOrWhiteSpace(input.CustomerName) || input.CustomerName.Length > 100 ||
            string.IsNullOrWhiteSpace(input.Product) || input.Product.Length > 100 || input.Quantity is < 1 or > 1000)
            return Error(400, "customerName and product must be 1 to 100 nonblank characters; quantity must be 1 to 1000.");

        var id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(keys[0].Value)));
        var proposed = new Order(id, input.CustomerName, input.Product, input.Quantity, DateTimeOffset.UtcNow);
        if (await store.TryCreateAsync(proposed))
            return Response(201, proposed);

        var original = await store.GetAsync(id);
        if (original is null)
            return Error(500, "Unable to retrieve the original order.");
        if (original.CustomerName != input.CustomerName || original.Product != input.Product || original.Quantity != input.Quantity)
            return Error(409, "Idempotency-Key was already used with a different order.");
        return Response(200, original);
    }

    private static APIGatewayHttpApiV2ProxyResponse Error(int status, string message) => Response(status, new { error = message });

    private static APIGatewayHttpApiV2ProxyResponse Response(int status, object body) => new()
    {
        StatusCode = status,
        Headers = new Dictionary<string, string> { ["content-type"] = "application/json" },
        Body = JsonSerializer.Serialize(body, JsonOptions)
    };
}
