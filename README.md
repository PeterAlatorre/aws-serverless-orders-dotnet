# Serverless orders API (.NET 10)

A fictional, single-tenant portfolio demo: API Gateway HTTP API → .NET 10 Lambda → DynamoDB, with a transactional outbox → SQS → an idempotent Lambda projection. Both routes use API Gateway's `AWS_IAM` authorization; a deployed caller also needs permission to invoke the API.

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

JSON property order and whitespace do not affect replay comparison; string values are compared exactly. The ID is the lowercase SHA-256 digest of the key. A DynamoDB transaction conditionally creates both the order and its outbox entry only if that ID does not exist. Transient transaction conflicts get up to two retries with jitter. A failed order condition is followed by a strongly consistent read to return the winner or report a conflict. Thus concurrent attempts, including attempts with different payloads, cannot create two records for one key. No expiration or deletion is implemented: a key remains bound to its order while the record exists.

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

The last command starts an in-memory DynamoDB Local, creates the local `Orders` and `OrdersOutbox` tables, and runs SAM's local API at `http://127.0.0.1:3000`. Data is lost when the database container stops. Leave it running and, in a second terminal at the repository root, run:

```bash
./scripts/smoke-test.sh
```

Expect HTTP 201 for creation, 200 for identical replay, 409 for conflicting replay, and 200 for GET. With a curl version supporting `--parallel`, the smoke test also expects one 201 and four 200 responses for concurrent retries; otherwise it reports that this check was skipped. SAM local does not enforce the deployed API Gateway IAM authorizer; this smoke test does not prove authorization.

For integration tests against the same local database, run:

```bash
DYNAMODB_TEST_URL=http://127.0.0.1:8000 dotnet test Orders.sln
```

The integration test creates and deletes temporary tables, races requests, tests atomic writes and duplicate projection writes, and uses a fake queue to test publication failure and retry. Without `DYNAMODB_TEST_URL` it is explicitly skipped; unit tests still run. Stop the local API with Ctrl-C, then remove local resources with:

```bash
docker compose -f infrastructure/local/compose.yaml down -v
```

## Asynchronous processing and retries

The order and an outbox item containing only the order ID are committed atomically. Once per minute a scheduled publisher scans pending entries, sends `{"eventId":"OrderCreated:<order-id>","orderId":"<order-id>","type":"OrderCreated"}` to the standard queue, and deletes each entry only after a successful send. If SQS is unavailable the item remains for later schedules. A crash or failed delete after sending can publish duplicates; the event ID is stable across retries. The ID comes from the client key, so **never put personal information in that key**. Customer name, product, and quantity are not in the event.

The consumer validates each message independently and conditionally writes its event ID and order ID to a separate projection table. That write is the demo's entire processing effect and its deduplication marker, atomically: concurrent or later duplicates do not create another effect. Failed records are returned via `ReportBatchItemFailures`; successful records are not retried as part of that batch. The queue has a 120-second visibility timeout, and SQS may move a repeatedly received message to its dedicated DLQ after `maxReceiveCount: 3`. The DLQ retains messages for 14 days.

This is deliberately a low-volume demonstration: scheduled table scans add latency and cost, have a 60-second execution limit, and are not an efficient high-throughput dispatcher. Monitor publisher errors, outbox backlog, message age, and DLQ depth; prolonged outages or an oversized backlog need operational intervention. Outbox entries are not subject to stream retention, but the queue and DLQ have finite retention. This does not implement a general exactly-once protocol: any future external side effect must itself be idempotent or coordinated atomically with its deduplication record. There is no ordering guarantee.

### What the checks prove

* **Local retry simulation:** `dotnet test Orders.sln --filter FullyQualifiedName~OrderEventTests` uses synthetic messages and an in-memory projection. It exercises duplicate delivery, one transient failure followed by a successful retry, partial batches, and a poison message that fails three simulated receives. It does not run SQS or move a message to a DLQ.
* **Local persistence/publication:** the DynamoDB Local integration test verifies atomic order/outbox creation, retries after a simulated queue outage, duplicate sends after a simulated delete failure, and conditional projection writes. The local API does not run the schedule or an SQS emulator; outbox items accumulate locally.
* **Infrastructure:** `sam validate --lint --template-file template.yaml` checks the SAM template; the .NET infrastructure test checks the configured queue, redrive limit, visibility timeout, and partial-batch response. These do not prove managed AWS behavior.
* **Deployed AWS behavior:** EventBridge, Lambda, SQS visibility/redrive, IAM, and DLQ movement require an actual deployment and are not verified here. SQS redrive is managed by AWS, not by the consumer or local tests; receive counts and timing are approximate.

For an **existing** deployment only (these commands require authorized AWS credentials; no deployment is performed by this demo), get the queue URL from the stack output and inspect it:

```bash
aws cloudformation describe-stacks --stack-name YOUR_STACK \
  --query 'Stacks[0].Outputs[?OutputKey==`OrdersDeadLetterQueueUrl`].OutputValue' --output text
aws sqs get-queue-attributes --queue-url YOUR_DLQ_URL \
  --attribute-names ApproximateNumberOfMessages ApproximateNumberOfMessagesNotVisible
aws sqs receive-message --queue-url YOUR_DLQ_URL --max-number-of-messages 10 \
  --attribute-names ApproximateReceiveCount SentTimestamp
```

Receiving temporarily hides messages; it does not delete them. Investigate and correct the cause before using SQS's managed redrive or manually replaying messages. Never include real customer data in a test message.

## Verification

The [CI workflow](.github/workflows/infrastructure.yml) validates and builds the SAM template, runs unit and integration tests against DynamoDB Local, and exercises the HTTP routes through SAM local. Tests run with synthetic data and without real AWS credentials. See [GitHub Actions](https://github.com/PeterAlatorre/aws-serverless-orders-dotnet/actions/workflows/infrastructure.yml) for results.

Not verified on AWS: deployment, API Gateway IAM authorization, managed Lambda, DynamoDB, SQS, EventBridge, or DLQ behavior. No AWS resources were created for this demo.
