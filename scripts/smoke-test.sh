#!/usr/bin/env bash
set -euo pipefail

API_URL="${API_URL:-http://127.0.0.1:3000}"
ORDERS_URL="${API_URL%/}/orders"
IDEMPOTENCY_KEY="smoke-$(date +%s)-$$-${RANDOM}"
ORDER_ID="$(printf '%s' "$IDEMPOTENCY_KEY" | sha256sum | cut -d ' ' -f 1)"
ORDER_JSON='{"customerName":"Fictional Customer","product":"Paper stars","quantity":2}'
CONFLICT_JSON='{"customerName":"Fictional Customer","product":"Paper moons","quantity":2}'

command -v curl >/dev/null || { echo "curl is required" >&2; exit 1; }
command -v sha256sum >/dev/null || { echo "sha256sum is required" >&2; exit 1; }
command -v python3 >/dev/null || { echo "python3 is required" >&2; exit 1; }
case "$API_URL" in
  http://127.0.0.1:*|http://localhost:*) ;;
  *) echo "API_URL must point to a local SAM endpoint (127.0.0.1 or localhost)" >&2; exit 1 ;;
esac

request() {
  local method="$1" url="$2" payload="${3:-}" key="${4:-$IDEMPOTENCY_KEY}"
  local result
  if [[ -n "$payload" ]]; then
    result="$(curl --silent --show-error --request "$method" \
      --header 'content-type: application/json' \
      --header "Idempotency-Key: $key" \
      --data "$payload" --write-out $'\n%{http_code}' "$url")"
  else
    result="$(curl --silent --show-error --request "$method" \
      --write-out $'\n%{http_code}' "$url")"
  fi
  RESPONSE_STATUS="${result##*$'\n'}"
  RESPONSE_BODY="${result%$'\n'*}"
}

validate_order() {
  python3 -c '
import json, sys
order = json.loads(sys.argv[1])
expected = {"id": sys.argv[2], "customerName": "Fictional Customer",
            "product": "Paper stars", "quantity": 2}
for key, value in expected.items():
    if order.get(key) != value:
        raise SystemExit(f"unexpected {key}: {order.get(key)!r}")
if not isinstance(order.get("createdAt"), str) or not order["createdAt"]:
    raise SystemExit("response is missing createdAt")
' "$1" "$2"
}

request POST "$ORDERS_URL" "$ORDER_JSON"
if [[ "$RESPONSE_STATUS" != 201 ]]; then
  printf 'Expected initial POST to return HTTP 201, got HTTP %s: %s\n' \
    "$RESPONSE_STATUS" "$RESPONSE_BODY" >&2
  exit 1
fi
validate_order "$RESPONSE_BODY" "$ORDER_ID"
INITIAL_BODY="$RESPONSE_BODY"
echo "POST /orders: HTTP 201"

request POST "$ORDERS_URL" "$ORDER_JSON"
if [[ "$RESPONSE_STATUS" != 200 ]]; then
  printf 'Expected replay POST to return HTTP 200, got HTTP %s: %s\n' \
    "$RESPONSE_STATUS" "$RESPONSE_BODY" >&2
  exit 1
fi
validate_order "$RESPONSE_BODY" "$ORDER_ID"
python3 -c 'import json,sys; assert json.loads(sys.argv[1]) == json.loads(sys.argv[2]), "replay returned a different order"' \
  "$INITIAL_BODY" "$RESPONSE_BODY"
echo "Replay POST /orders: HTTP 200"

request POST "$ORDERS_URL" "$CONFLICT_JSON"
if [[ "$RESPONSE_STATUS" != 409 ]]; then
  printf 'Expected conflicting POST to return HTTP 409, got HTTP %s: %s\n' \
    "$RESPONSE_STATUS" "$RESPONSE_BODY" >&2
  exit 1
fi
echo "Conflicting POST /orders: HTTP 409"

request GET "$ORDERS_URL/$ORDER_ID"
if [[ "$RESPONSE_STATUS" != 200 ]]; then
  printf 'Expected GET to return HTTP 200, got HTTP %s: %s\n' \
    "$RESPONSE_STATUS" "$RESPONSE_BODY" >&2
  exit 1
fi
validate_order "$RESPONSE_BODY" "$ORDER_ID"
echo "GET /orders/$ORDER_ID: HTTP 200"

if curl --help all 2>/dev/null | grep -q -- '--parallel'; then
  concurrent_key="${IDEMPOTENCY_KEY}-concurrent"
  concurrent_id="$(printf '%s' "$concurrent_key" | sha256sum | cut -d ' ' -f 1)"
  concurrent_args=(--parallel --parallel-immediate --silent --show-error
    --request POST --header 'content-type: application/json'
    --header "Idempotency-Key: $concurrent_key" --data "$ORDER_JSON")
  for _ in 1 2 3 4 5; do
    concurrent_args+=(--write-out '%{http_code}\n' --output /dev/null "$ORDERS_URL")
  done
  statuses="$(curl "${concurrent_args[@]}")"
  created_count="$(printf '%s\n' "$statuses" | grep -cx '201' || true)"
  replay_count="$(printf '%s\n' "$statuses" | grep -cx '200' || true)"
  if [[ "$created_count" != 1 || "$replay_count" != 4 ]]; then
    printf 'Expected one concurrent create and four replays. HTTP statuses:\n%s\n' \
      "$statuses" >&2
    exit 1
  fi
  request GET "$ORDERS_URL/$concurrent_id"
  if [[ "$RESPONSE_STATUS" != 200 ]]; then
    printf 'Concurrent order was not readable: HTTP %s: %s\n' \
      "$RESPONSE_STATUS" "$RESPONSE_BODY" >&2
    exit 1
  fi
  validate_order "$RESPONSE_BODY" "$concurrent_id"
  echo "Concurrent replay POSTs: one HTTP 201 and four HTTP 200"
else
  echo "Skipping concurrent requests (curl lacks parallel support)"
fi
