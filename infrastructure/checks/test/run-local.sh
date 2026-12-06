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

CHECK_ARGS=(--rate-limit)
run() { # label expected-exit stub-env...: CHECK_ARGS are extra script options, the script's own env is inherited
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
    --connect-ip 127.0.0.1 --port "$port" --health-port "$closed_port" --insecure "${CHECK_ARGS[@]}")" || status=$?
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

refute_line() { # pattern: the output of the last run must not contain it
  if grep -qE "$1" <<<"$CHECK_OUTPUT"; then
    echo "unexpected line: $1" >&2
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

# Cloudflare Access in front of the app host (infrastructure.md §5.3).
SECRET=s3cr3t-token-value
export STUB_ACCESS=1 STUB_TOKEN_ID=id123.access STUB_TOKEN_SECRET="$SECRET" STUB_LEAK_LOG="$work/leak.log"
: >"$STUB_LEAK_LOG"
run "Access, no token: APP checks SKIP" 0 STUB_BREAK=0
for id in APP-HSTS APP-HEADERS APP-API-401 APP-DEVICE-BLOCKED APP-HEALTH; do
  expect_line "^SKIP  $id .*Cloudflare Access answers"
done
expect_line '^PASS  APP-HEALTHZ'
CF_ACCESS_CLIENT_ID=id123.access CF_ACCESS_CLIENT_SECRET="$SECRET" run "Access, service token: APP checks run" 0 STUB_BREAK=0
for id in APP-HEADERS APP-API-401 APP-DEVICE-BLOCKED APP-HEALTH; do
  expect_line "^PASS  $id "
done
expect_line 'service token sent to app.stub.test only'
refute_line "$SECRET|id123"
if [[ -s "$STUB_LEAK_LOG" ]]; then echo "the service token reached another host:" >&2; cat "$STUB_LEAK_LOG" >&2; exit 1; fi
CF_ACCESS_CLIENT_ID=id123.access CF_ACCESS_CLIENT_SECRET=wrong-secret run "Access, wrong token: SKIP, not FAIL" 0 STUB_BREAK=0
expect_line 'Access still redirects'
expect_line '^SKIP  APP-HEADERS '
refute_line 'wrong-secret'
for code in 401 403; do
  CF_ACCESS_CLIENT_ID=id123.access CF_ACCESS_CLIENT_SECRET=wrong-secret run "Access rejects the token with $code: one FAIL" 1 STUB_ACCESS_REJECT=$code
  expect_line "^FAIL  APP-ACCESS .*rejected the service token with $code"
  refute_line '^FAIL  APP-(HEADERS|API-401|HEALTH|DEVICE-BLOCKED)'
done
unset STUB_ACCESS
half_status=0
half_output="$(CF_ACCESS_CLIENT_ID=only-an-id "$here/../external-check.sh" --app a --device b 2>&1)" || half_status=$?
if ((half_status != 2)); then echo "half a token must exit 2, got $half_status" >&2; exit 1; fi
if grep -q 'only-an-id' <<<"$half_output"; then echo "token echoed" >&2; exit 1; fi

# TLS and origin through a fake openssl (no legacy TLS) and a fake nmap. The exit code is not the point
# here (ORIGIN-HTTP probes this machine's ports 80/443), the verdict lines are.
mkdir "$work/bin"
ln -s "$here/fake-nmap.sh" "$work/bin/nmap"
ln -s "$here/fake-openssl.sh" "$work/bin/openssl"
export FAKE_NMAP_LOG="$work/nmap.log" EXTERNAL_CHECK_TEST_TOOLS=1
CHECK_ARGS=(--origin-ip 192.0.2.1)
tools_run() { # label tls scan
  : >"$FAKE_NMAP_LOG"
  PATH="$work/bin:$PATH" FAKE_NMAP_TLS="$2" FAKE_NMAP_SCAN="$3" run "$1" "${4:-0}" STUB_BREAK=0
}
tools_run "TLS via nmap: TLS 1.2+ only, clean origin" ok clean
expect_line '^PASS  TLS-APP .*only TLSv1.2 TLSv1.3'
expect_line '^PASS  TLS-DEV '
expect_line '^PASS  ORIGIN-PORTS '
grep -q -- '--min-rate' "$FAKE_NMAP_LOG" || { echo "origin scan lost its pacing" >&2; exit 1; }
grep -q -- '--host-timeout 10m' "$FAKE_NMAP_LOG" || { echo "origin scan lost its host timeout" >&2; exit 1; }
tools_run "TLS via nmap: TLS 1.0 offered, open origin port" old open 1
expect_line '^FAIL  TLS-APP .*TLSv1.0'
expect_line '^FAIL  TLS-DEV '
expect_line '^FAIL  ORIGIN-PORTS .*5432'
tools_run "TLS via nmap: no answer, scan timed out" none timeout
expect_line '^SKIP  TLS-APP '
expect_line '^SKIP  ORIGIN-PORTS .*no verdict'
echo "local test OK"
