# Serverless orders API (.NET 10)

A fictional, single-tenant portfolio demo: API Gateway HTTP API → .NET 10 Lambda → DynamoDB. Both routes use API Gateway's `AWS_IAM` authorization. The Lambda role can only `PutItem` and `GetItem` on the orders table; a deployed caller also needs permission to invoke the API.

## Contract

`POST /orders` requires an `Idempotency-Key` header: 1–128 visible ASCII characters, without commas or spaces. Use a fresh random UUID for each new order and reuse it only for retries. Example fictional request:

```json
{"customerName":"Fictional Customer","product":"Paper stars","quantity":2}
```

The JSON body is limited to 16 KiB. `customerName` and `product` must each be nonblank strings of at most 100 characters; `quantity` is an integer from 1 to 1000. Unknown fields are rejected. The response is JSON containing `id`, `customerName`, `product`, `quantity`, and `createdAt` (UTC).

| Result | HTTP status |
| --- | --- |
| New order | 201 |
| Same key and same field values, including concurrent retries | 200, with the original order |
| Same key and different field values | 409 |
| Missing/invalid key, invalid JSON or fields, invalid order ID | 400 |
| Body larger than 16 KiB | 413 |
| `GET /orders/{id}` found / not found | 200 / 404 |
| Unexpected storage error | 500 |

JSON property order and whitespace do not affect replay comparison; string values are compared exactly. The ID is the lowercase SHA-256 digest of the key. A conditional `PutItem` creates the whole order only if that ID does not exist. A failed condition is followed by a strongly consistent read to return the winner or report a conflict. Thus concurrent attempts, including attempts with different payloads, cannot create two records for one key. No expiration or deletion is implemented: a key remains bound to its order while the record exists.

The ID is not a secret and can be derived from a known key. Do not put sensitive data in keys. IAM authentication here does **not** isolate individual callers or provide per-user ownership; all authorized callers share the same key space and can read orders by ID. This is a demo, not a multi-tenant production design.

## Local development

Prerequisites: .NET 10 SDK, Docker with Compose, AWS SAM CLI with `dotnet10` support, AWS CLI, curl, Python 3, and `sha256sum`. No AWS account or real credentials are needed. From the repository root:

```bash
dotnet restore Orders.sln
dotnet build Orders.sln
dotnet test Orders.sln
sam build
./scripts/local-dev.sh
```

The last command starts an in-memory DynamoDB Local, creates the local `Orders` table, and runs SAM's local API at `http://127.0.0.1:3000`. Data is lost when the database container stops. Leave it running and, in a second terminal at the repository root, run:

```bash
./scripts/smoke-test.sh
```

Expect HTTP 201 for creation, 200 for identical replay, 409 for conflicting replay, and 200 for GET. With a curl version supporting `--parallel`, the smoke test also expects one 201 and four 200 responses for concurrent retries; otherwise it reports that this check was skipped. SAM local does not enforce the deployed API Gateway IAM authorizer; this smoke test does not prove authorization.

For integration tests against the same local database, run:

```bash
DYNAMODB_TEST_URL=http://127.0.0.1:8000 dotnet test Orders.sln
```

The integration test creates and deletes its own temporary table, races identical and conflicting requests, and checks the item count. Without `DYNAMODB_TEST_URL` it is explicitly skipped; unit tests still run. Stop the local API with Ctrl-C, then remove local resources with:

```bash
docker compose -f infrastructure/local/compose.yaml down -v
```

## Verification

The [CI workflow](.github/workflows/infrastructure.yml) validates and builds the SAM template, runs unit and integration tests against DynamoDB Local, and exercises the HTTP routes through SAM local. Tests run with synthetic data and without real AWS credentials. See [GitHub Actions](https://github.com/PeterAlatorre/aws-serverless-orders-dotnet/actions/workflows/infrastructure.yml) for results.

Not verified on AWS: deployment, API Gateway IAM authorization, the managed Lambda `dotnet10` runtime, or a managed DynamoDB table. No AWS resources were created for this demo.
