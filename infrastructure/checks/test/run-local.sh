#!/usr/bin/env bash
# Exercises external-check.sh against stub-edge.py on a free local port: once with a correct stub
# (must exit 0) and once with STUB_BREAK=1 (must exit 1). Starts and stops its own server.
set -euo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
work="$(mktemp -d)"
pid=""
cleanup() {
  if [[ -n "$pid" ]]; then kill "$pid" 2>/dev/null || true; fi
  rm -rf "$work"
}
trap cleanup EXIT

port="$(python3 -c 'import socket; s = socket.socket(); s.bind(("127.0.0.1", 0)); print(s.getsockname()[1])')"
closed_port="$(python3 -c 'import socket; s = socket.socket(); s.bind(("127.0.0.1", 0)); print(s.getsockname()[1])')"
openssl req -x509 -newkey rsa:2048 -nodes -days 1 -subj "/CN=stub" -keyout "$work/key.pem" -out "$work/cert.pem" 2>/dev/null

run() { # label expected-exit env...
  local label="$1" expected="$2" status=0 ready=0 output
  shift 2
  env "$@" python3 "$here/stub-edge.py" "$port" "$work/cert.pem" "$work/key.pem" app.stub.test device.stub.test &
  pid=$!
  for _ in $(seq 1 50); do
    if curl -sk -o /dev/null "https://127.0.0.1:$port/"; then ready=1; break; fi
    sleep 0.1
  done
  if ((!ready)); then echo "the stub never became ready: $label" >&2; exit 1; fi
  echo "=== $label (expect exit $expected)"
  output="$("$here/../external-check.sh" --app app.stub.test --device device.stub.test \
    --connect-ip 127.0.0.1 --port "$port" --health-port "$closed_port" --insecure --rate-limit)" || status=$?
  echo "$output"
  kill "$pid"
  wait "$pid" 2>/dev/null || true
  pid=""
  if ((status != expected)); then
    echo "UNEXPECTED exit $status for: $label" >&2
    exit 1
  fi
  CHECK_OUTPUT="$output"
}

expect_line() { # pattern: the output of the last run must contain it
  if ! grep -qE "$1" <<<"$CHECK_OUTPUT"; then
    echo "missing expected line: $1" >&2
    exit 1
  fi
}

"$here/../external-check.sh" --self-test
run "correct stub" 0 STUB_BREAK=0
expect_line '^PASS  RATE-LIMIT'
expect_line '^PASS  APP-HEADERS'
expect_line '^PASS  DEV-BLOCKED'
run "broken stub" 1 STUB_BREAK=1
for id in APP-HEADERS APP-HEALTHZ DEV-BLOCKED RATE-LIMIT; do
  expect_line "^FAIL  $id "
done
echo "local test OK"
