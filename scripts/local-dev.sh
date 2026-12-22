#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
COMPOSE_FILE="$ROOT_DIR/infrastructure/local/compose.yaml"
REGION="${LOCAL_AWS_REGION:-us-east-1}"
TABLE="${TABLE_NAME:-Orders}"
OUTBOX_TABLE="${OUTBOX_TABLE_NAME:-OrdersOutbox}"
ENDPOINT="http://127.0.0.1:8000"
LOCAL_ENV=(
  env -i
  "PATH=$PATH"
  "HOME=${HOME:-/home/runner}"
  "AWS_ACCESS_KEY_ID=local"
  "AWS_SECRET_ACCESS_KEY=local"
  "AWS_SESSION_TOKEN=local"
  "AWS_REGION=$REGION"
  "AWS_DEFAULT_REGION=$REGION"
  "AWS_EC2_METADATA_DISABLED=true"
  "AWS_CONFIG_FILE=/dev/null"
  "AWS_SHARED_CREDENTIALS_FILE=/dev/null"
  "SAM_CLI_TELEMETRY=0"
)

command -v docker >/dev/null || { echo "docker is required" >&2; exit 1; }
command -v aws >/dev/null || { echo "AWS CLI is required" >&2; exit 1; }
command -v sam >/dev/null || { echo "AWS SAM CLI is required" >&2; exit 1; }

docker compose -f "$COMPOSE_FILE" up -d

run_local_aws() {
  "${LOCAL_ENV[@]}" aws --endpoint-url "$ENDPOINT" --region "$REGION" "$@"
}

ready=0
for _ in $(seq 1 30); do
  if run_local_aws dynamodb list-tables >/dev/null 2>&1; then
    ready=1
    break
  fi
  sleep 1
done
if [[ "$ready" != 1 ]]; then
  echo "DynamoDB Local did not become ready at $ENDPOINT" >&2
  exit 1
fi

for table in "$TABLE" "$OUTBOX_TABLE"; do
  if ! run_local_aws dynamodb describe-table --table-name "$table" >/dev/null 2>&1; then
    run_local_aws dynamodb create-table \
      --table-name "$table" \
      --attribute-definitions AttributeName=id,AttributeType=S \
      --key-schema AttributeName=id,KeyType=HASH \
      --billing-mode PAY_PER_REQUEST >/dev/null
  fi
done

echo "DynamoDB Local is ready at $ENDPOINT (table: $TABLE)"
echo "Starting SAM API at http://127.0.0.1:${SAM_LOCAL_PORT:-3000}"
cd "$ROOT_DIR"
exec "${LOCAL_ENV[@]}" sam local start-api \
  --host 127.0.0.1 \
  --port "${SAM_LOCAL_PORT:-3000}" \
  --docker-network orders-local \
  --parameter-overrides "DynamoDbServiceUrl=http://dynamodb:8000" "TableName=$TABLE" "OutboxTableName=$OUTBOX_TABLE"
