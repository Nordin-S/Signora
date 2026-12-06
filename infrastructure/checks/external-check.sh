#!/usr/bin/env bash
# External security check (spec §19 "Security", security.md §7 M7: OPS-1, OPS-2, PAIR-7 WAF part, WEB-3).
# Run it from outside the house and the host's network, for example a GitHub Codespace
# (infrastructure.md §9.1). Read-only, except the opt-in --rate-limit check.
#
#   external-check.sh --app app.example.com --device device.example.com \
#       [--origin-ip IP]... [--media-url URL] [--rate-limit]
#
# Prints PASS / FAIL / SKIP per check, then maps every §19 Security item to a check or to its
# evidence elsewhere. Exits 1 on any FAIL. A check whose tool is missing is a SKIP, never a PASS.
# Needs bash 4+, curl; dig, openssl and nmap for the checks that use them.
# Optional Cloudflare Access service token, from the environment only (never an option, so it stays out
# of the process list and the shell history): CF_ACCESS_CLIENT_ID and CF_ACCESS_CLIENT_SECRET. It is
# sent to the app host only, so the APP-* checks see the app's own response instead of Access's.
set -euo pipefail

# ---------------------------------------------------------------------------------------------
# What the real stack answers. Change expectations here, nowhere else.
# ---------------------------------------------------------------------------------------------
EXPECT_HEALTHZ=200            # app /healthz (public, for uptime monitors)
EXPECT_UNAUTH=401             # /api/v1 without a session; /device/v1 without a token
EXPECT_WAF_BLOCK=403          # Cloudflare WAF custom rule "Block" (infrastructure.md §5.4)
EXPECT_HEALTH_PUBLIC=404      # /health/* lives on port 8081 only; on the public host the app answers 404
EXPECT_RATE_LIMITED=429       # pairing past its burst (api-spec.md §7: 120/hour, burst 30)
EXPECT_MEDIA_EXPIRED=403      # R2/S3 answer for an expired presigned URL
HSTS_MIN_AGE=15552000         # 6 months (infrastructure.md §5.2)
PATH_API="/api/v1/devices"             # management API, session auth
PATH_DEVICE_ON_APP="/device/v1/check-in"
PATH_DEVICE_API="/device/v1/check-in"  # POST without a token
PATH_PAIRING="/device/v1/pairing"
PATHS_DEVICE_HOST_BLOCKED=("/" "/healthz" "/api/v1/devices" "/health/ready" "/assets/index.js" "/auth/login")
PATHS_APP_HEALTH=("/health/live" "/health/ready")
HEALTH_PORT=8081
RATE_LIMIT_MAX_REQUESTS=60             # burst 30, +1 per 30 s: a 429 must show well before this
NMAP_PORTS="1-65535"
# Origin scan pacing. An origin that drops (no RST) made the default -T4 scan take ~25 min. A fixed
# send rate bounds it: 65535 ports / 1000 pps ~ 66 s per pass, at most 3 passes (--max-retries 2).
NMAP_PACING=(--min-rate 1000 --max-retries 2 --max-rtt-timeout 1s)
NMAP_HOST_TIMEOUT=10m
CURL_TIMEOUT=15
# CSP directives the SPA must send (api-spec.md §2, WEB-3).
CSP_REQUIRED=("default-src 'self'" "script-src 'self'" "frame-ancestors 'none'" "base-uri 'none'" "form-action 'self'")
# Cloudflare's published ranges (https://www.cloudflare.com/ips/). Refresh when Cloudflare changes them.
CF_V4=(173.245.48.0/20 103.21.244.0/22 103.22.200.0/22 103.31.4.0/22 141.101.64.0/18 108.162.192.0/18
  190.93.240.0/20 188.114.96.0/20 197.234.240.0/22 198.41.128.0/17 162.158.0.0/15 104.16.0.0/13
  104.24.0.0/14 172.64.0.0/13 131.0.72.0/22)
CF_V6_PREFIXES=(2400:cb00: 2606:4700: 2803:f800: 2405:b500: 2405:8100: 2c0f:f248: 2a06:98c0: 2a06:98c1:
  2a06:98c2: 2a06:98c3: 2a06:98c4: 2a06:98c5: 2a06:98c6: 2a06:98c7:)

# §19 "Security" items -> check IDs below, and evidence elsewhere. An item with no check ID is
# covered by evidence only: this script does not verify it.
SPEC_ITEMS=(
  "Application is accessible through Cloudflare Tunnel"
  "No direct application server inbound exposure exists"
  "Database is inaccessible from the public internet"
  "Devices use unique credentials"
  "Device credentials can be revoked"
  "Organization access is enforced"
  "Media download links expire"
  "Administrative operations are audited"
)
SPEC_CHECKS=(
  "DNS-APP DNS-DEV TLS-APP TLS-DEV APP-HSTS APP-HEALTHZ"
  "ORIGIN-HTTP ORIGIN-PORTS APP-HEALTH-PORT APP-HEALTH DEV-BLOCKED APP-DEVICE-BLOCKED"
  "ORIGIN-PORTS"
  "DEV-UNAUTH"
  ""
  "APP-API-401"
  "MEDIA-EXPIRED"
  ""
)
SPEC_EVIDENCE=(
  "OPS-1: only cloudflared exposes the app; its token is a Docker secret (G14, infrastructure.md §3)"
  "docker-compose.yml publishes no ports (infrastructure.md §2, §3); the API trusts CF-Connecting-IP from cloudflared only (NET-1, tests ClientIpTests)"
  "OPS-2: internal-only Docker network, no published ports (infrastructure.md §2)"
  "tests PairingTests and TokenTests: an Ed25519 key per device, single-use challenge; no shared bearer token exists"
  "tests RevocationTests.A_revoked_device_is_401_on_its_next_request_and_403_on_its_next_token; the M1 demo on the Pi"
  "tests CrossTenantTests (every /api/v1 endpoint), DeviceEndpointsTests and CrossTenantEndpoints (DEV-1, DEV-2)"
  "tests MediaUrlsTests (X-Amz-Expires 899/900, expiresAt within 15 min)"
  "tests AuditActorTests, DeviceEndpointsTests (device.created / updated / revoked rows), DeviceRateLimitTests (device.pairing_rejected, PAIR-12)"
)

# ---------------------------------------------------------------------------------------------
usage() {
  cat <<USAGE
Usage: $0 --app HOST --device HOST [options]
  --app HOST          dashboard hostname, e.g. app.example.com
  --device HOST       device-API hostname, e.g. device.example.com
  --origin-ip IP      public IP of the house or the VM (repeatable): no TCP port may be open (nmap)
  --media-url URL     an EXPIRED presigned GET URL: it must answer $EXPECT_MEDIA_EXPIRED
  --rate-limit        also check pairing's 429 + Retry-After. Opt-in: it locks this IP out for a
                      short while and makes the API audit one device.pairing_rejected row
  --self-test         check the Cloudflare range matching offline, then exit
  --nmap-ports SPEC   ports for the origin scan (default $NMAP_PORTS)
Environment:
  CF_ACCESS_CLIENT_ID, CF_ACCESS_CLIENT_SECRET   Cloudflare Access service token (both or none);
                      sent to --app only, so the APP-* checks run through Access instead of SKIPping
Test options (against a local stub, see infrastructure/checks/test/):
  --health-port N     (test only) the port expected closed instead of 8081
  --connect-ip IP --port N --insecure   reach both hostnames at IP:N and accept a self-signed
                                         certificate; DNS, legacy-TLS and origin checks are SKIPped
USAGE
}

SELF_TEST=0
APP="" DEVICE="" MEDIA_URL="" RATE_LIMIT=0 CONNECT_IP="" PORT=443 INSECURE=0
ORIGIN_IPS=()
while (($#)); do
  case "$1" in
    --app) APP="${2:?}"; shift 2 ;;
    --device) DEVICE="${2:?}"; shift 2 ;;
    --origin-ip) ORIGIN_IPS+=("${2:?}"); shift 2 ;;
    --media-url) MEDIA_URL="${2:?}"; shift 2 ;;
    --rate-limit) RATE_LIMIT=1; shift ;;
    --nmap-ports) NMAP_PORTS="${2:?}"; shift 2 ;;
    --connect-ip) CONNECT_IP="${2:?}"; shift 2 ;;
    --port) PORT="${2:?}"; shift 2 ;;
    --health-port) HEALTH_PORT="${2:?}"; shift 2 ;;
    --insecure) INSECURE=1; shift ;;
    --self-test) SELF_TEST=1; shift ;;
    -h | --help) usage; exit 0 ;;
    *) echo "unknown option: $1" >&2; usage >&2; exit 2 ;;
  esac
done
if ((!SELF_TEST)) && [[ -z "$APP" || -z "$DEVICE" ]]; then usage >&2; exit 2; fi
TEST_MODE=0
if [[ -n "$CONNECT_IP" ]]; then TEST_MODE=1; fi
# Test only: run the TLS and origin checks in test mode too, against fake openssl/nmap on the PATH.
TEST_TOOLS="${EXTERNAL_CHECK_TEST_TOOLS:-0}"

WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

# The service token goes to curl through a private config file, never its argument list.
ACCESS_TOKEN=0 ACCESS_CONF="$WORK/access.curl"
if [[ -n "${CF_ACCESS_CLIENT_ID:-}${CF_ACCESS_CLIENT_SECRET:-}" ]]; then
  if [[ -z "${CF_ACCESS_CLIENT_ID:-}" || -z "${CF_ACCESS_CLIENT_SECRET:-}" ]]; then
    echo "set both CF_ACCESS_CLIENT_ID and CF_ACCESS_CLIENT_SECRET, or neither" >&2
    exit 2
  fi
  if [[ ! "$CF_ACCESS_CLIENT_ID" =~ ^[A-Za-z0-9._-]+$ || ! "$CF_ACCESS_CLIENT_SECRET" =~ ^[A-Za-z0-9._-]+$ ]]; then
    echo "CF_ACCESS_CLIENT_ID / CF_ACCESS_CLIENT_SECRET contain unexpected characters (not echoed)" >&2
    exit 2
  fi
  (
    umask 077
    printf 'header = "CF-Access-Client-Id: %s"\nheader = "CF-Access-Client-Secret: %s"\n' \
      "$CF_ACCESS_CLIENT_ID" "$CF_ACCESS_CLIENT_SECRET" >"$ACCESS_CONF"
  )
  ACCESS_TOKEN=1
  unset CF_ACCESS_CLIENT_ID CF_ACCESS_CLIENT_SECRET
fi
declare -A STATUS=()
FAILS=0 SKIPS=0 PASSES=0

# record ID VERDICT MESSAGE: prints one line and keeps the worst verdict per ID for the mapping.
record() {
  local id="$1" verdict="$2" msg="$3" old="${STATUS[$1]:-}"
  printf '%-5s %-18s %s\n' "$verdict" "$id" "$msg"
  case "$verdict" in
    FAIL) FAILS=$((FAILS + 1)); STATUS[$id]=FAIL ;;
    PASS) PASSES=$((PASSES + 1)); [[ "$old" == FAIL ]] || STATUS[$id]=PASS ;;
    SKIP) SKIPS=$((SKIPS + 1)); [[ -n "$old" ]] || STATUS[$id]=SKIP ;;
  esac
}
pass() { record "$1" PASS "$2"; }
fail() { record "$1" FAIL "$2"; }
skip() { record "$1" SKIP "$2"; }
need() { command -v "$1" >/dev/null 2>&1; }

# req METHOD HOST PATH [curl args...]: sets CODE (000 on a transport error) and the HDR / BODY files.
CODE="" HDR="$WORK/headers" BODY="$WORK/body"
req() {
  local method="$1" host="$2" path="$3"
  shift 3
  : >"$HDR"
  : >"$BODY"
  local args=(-sS --max-time "$CURL_TIMEOUT" -o "$BODY" -D "$HDR" -w '%{http_code}' -X "$method")
  if ((INSECURE)); then args+=(-k); fi
  if [[ -n "$CONNECT_IP" ]]; then args+=(--resolve "$host:$PORT:$CONNECT_IP"); fi
  if ((ACCESS_TOKEN)) && [[ "$host" == "$APP" && "$host" != "$DEVICE" ]]; then args+=(-K "$ACCESS_CONF"); fi
  CODE="$(curl "${args[@]}" "$@" "https://$host:$PORT$path" 2>/dev/null)" || CODE="000"
  : >>"$HDR"
  : >>"$BODY"
}
header() { grep -i "^$1:" "$HDR" | tail -n1 | sed -e 's/^[^:]*:[[:space:]]*//' -e 's/\r$//' || true; }

# probe CURL_ARGS... URL: classifies a TCP/HTTP probe as "open" (an HTTP answer, or a TLS-level failure
# after connecting), "closed" (connection refused or timed out) or "error" (anything else: bad URL,
# DNS, missing curl). Sets PROBE_CODE to the HTTP status (000 when none).
PROBE_CODE=000
probe() {
  local rc=0
  PROBE_CODE="$(curl -sS -k --max-time 8 --connect-timeout 5 -o /dev/null -w '%{http_code}' "$@" 2>/dev/null)" || rc=$?
  if [[ "$PROBE_CODE" != 000 ]]; then echo open; return; fi
  case "$rc" in
    0) echo open ;;
    7 | 28) echo closed ;;
    35 | 52 | 56 | 58 | 60 | 66 | 77 | 83 | 90) echo open ;;
    *) echo error ;;
  esac
}

# --- DNS ---------------------------------------------------------------------------------------
ip4_to_int() {
  local a b c d
  IFS=. read -r a b c d <<<"$1"
  echo $(((a << 24) | (b << 16) | (c << 8) | d))
}
in_cidr() { # IP CIDR
  local ip="$1" net="${2%/*}" bits="${2#*/}" mask
  mask=$(((0xFFFFFFFF << (32 - bits)) & 0xFFFFFFFF))
  ((($(ip4_to_int "$ip") & mask) == ($(ip4_to_int "$net") & mask)))
}
is_cloudflare() {
  local ip="$1" c p
  if [[ "$ip" == *:* ]]; then
    ip="${ip,,}"
    for p in "${CF_V6_PREFIXES[@]}"; do
      if [[ "$ip" == "$p"* ]]; then return 0; fi
    done
    return 1
  fi
  for c in "${CF_V4[@]}"; do
    if in_cidr "$ip" "$c"; then return 0; fi
  done
  return 1
}
check_dns() { # ID HOST
  local id="$1" host="$2" ips ip n=0 bad=()
  if ((TEST_MODE)); then skip "$id" "test mode: no real DNS"; return; fi
  if ! need dig; then skip "$id" "dig is not installed (apt install dnsutils)"; return; fi
  ips="$({ dig +short A "$host"; dig +short AAAA "$host"; } | grep -E '^[0-9a-fA-F]*[.:][0-9a-fA-F.:]*$' || true)"
  while read -r ip; do
    if [[ -z "$ip" ]]; then continue; fi
    n=$((n + 1))
    if ! is_cloudflare "$ip"; then bad+=("$ip"); fi
  done <<<"$ips"
  if ((n == 0)); then fail "$id" "$host does not resolve"
  elif ((${#bad[@]})); then fail "$id" "$host resolves outside Cloudflare's ranges: ${bad[*]} (record not proxied?)"
  else pass "$id" "$host resolves to $n Cloudflare address(es) only"; fi
}

# --- TLS ---------------------------------------------------------------------------------------
# tls_via_nmap ID HOST WHY: for an openssl that cannot offer TLS 1.0/1.1 (OpenSSL 3.x on Ubuntu 24.04
# and in Codespaces). nmap lists the protocol versions the server offers: only 1.2+ is a PASS.
tls_via_nmap() {
  local id="$1" host="$2" why="$3" out versions v old=()
  if ! need nmap; then skip "$id" "$why, and nmap is not installed (apt install nmap)"; return; fi
  out="$(timeout 180 nmap -Pn -n --script ssl-enum-ciphers -p 443 "$host" 2>/dev/null || true)"
  versions="$(grep -oE '(SSLv3|TLSv1\.[0-3]):' <<<"$out" | tr -d ':' | sort -u | tr '\n' ' ' || true)"
  for v in $versions; do
    if [[ "$v" != TLSv1.2 && "$v" != TLSv1.3 ]]; then old+=("$v"); fi
  done
  if ((${#old[@]})); then fail "$id" "$host offers ${old[*]} (nmap ssl-enum-ciphers)"
  elif [[ -n "${versions// /}" ]]; then pass "$id" "$host offers only ${versions% } (nmap ssl-enum-ciphers; $why)"
  else skip "$id" "$host: nmap ssl-enum-ciphers listed no protocol version (network problem or timeout?)"; fi
}

check_tls() { # ID HOST
  local id="$1" host="$2" v out rc refused=() unknown=()
  if ((TEST_MODE && !TEST_TOOLS)); then skip "$id" "test mode: not Cloudflare's edge"; return; fi
  if ! need timeout; then skip "$id" "timeout (coreutils) is not installed"; return; fi
  if ! need openssl; then tls_via_nmap "$id" "$host" "openssl is not installed"; return; fi
  for v in tls1 tls1_1; do
    rc=0
    out="$(timeout 12 openssl s_client -connect "$host:443" -servername "$host" "-$v" </dev/null 2>&1)" || rc=$?
    if grep -qE 'Cipher is [A-Za-z0-9_-]+|Cipher +: [A-Za-z0-9_-]+' <<<"$out" \
      && ! grep -qE 'Cipher is \(NONE\)|Cipher +: 0000' <<<"$out"; then
      fail "$id" "$host accepted a $v handshake"
      return
    elif grep -qE 'alert protocol version|alert handshake failure|tlsv1 alert|wrong version number' <<<"$out"; then
      refused+=("$v")
    elif grep -qiE 'unknown option|no protocols available|unsupported protocol|invalid command' <<<"$out"; then
      unknown+=("$v")
    else
      skip "$id" "$host: no verdict for $v (openssl exit $rc, no protocol alert; network problem or timeout?)"
      return
    fi
  done
  if ((${#unknown[@]})); then
    tls_via_nmap "$id" "$host" "this openssl cannot offer ${unknown[*]}"
  else
    pass "$id" "$host refuses TLS 1.0 and 1.1 (protocol alert)"
  fi
}

# --- app ---------------------------------------------------------------------------------------
ACCESS=0
detect_access() {
  req GET "$APP" /
  if ((ACCESS_TOKEN)) && [[ "$CODE" =~ ^40[13]$ ]] && [[ -n "$(header cf-access-domain)" ]]; then
    ACCESS=1
    fail APP-ACCESS "Cloudflare Access rejected the service token with $CODE ($([[ "$CODE" == 401 ]] && echo "token unknown, expired or wrong secret" || echo "no Service Auth policy on the app allows it"), infrastructure.md §5.3); the APP-* checks that need the app's own response are skipped"
  elif [[ "$CODE" =~ ^30[1278]$ ]] && header location | grep -qi 'cloudflareaccess.com'; then
    ACCESS=1
    if ((ACCESS_TOKEN)); then
      echo "note: Cloudflare Access still redirects $APP with the service token sent: token expired, revoked or not allowed by a Service Auth policy; checks that need the SPA or the API are skipped"
    else
      echo "note: Cloudflare Access is in front of $APP; checks that need the SPA or the API are skipped (only /healthz is bypassed; set CF_ACCESS_CLIENT_ID and CF_ACCESS_CLIENT_SECRET to run them, infrastructure.md §5.3)"
    fi
  elif ((ACCESS_TOKEN)); then
    echo "note: Cloudflare Access service token sent to $APP only"
  fi
}
behind_access() { # ID: records a SKIP and succeeds when Access answers instead of the app
  if ((!ACCESS)); then return 1; fi
  skip "$1" "Cloudflare Access answers on $APP; this check needs the app's own response"
}

check_app() {
  local d missing=() h v p bad=() args state

  if ! behind_access APP-HSTS; then
    req GET "$APP" /
    v="$(header strict-transport-security)"
    if [[ "$v" =~ max-age=([0-9]+) ]] && ((BASH_REMATCH[1] >= HSTS_MIN_AGE)); then
      pass APP-HSTS "Strict-Transport-Security: $v"
    elif ((TEST_MODE)); then
      skip APP-HSTS "test mode: HSTS is set by Cloudflare, not the app"
    else
      fail APP-HSTS "missing or short HSTS (want max-age >= $HSTS_MIN_AGE), got '${v:-none}'"
    fi
  fi

  if ! behind_access APP-HEADERS; then
    req GET "$APP" /
    if [[ "$CODE" != 200 ]]; then
      fail APP-HEADERS "GET / answered $CODE, want 200 (SPA not served?)"
    else
      [[ "$(header x-content-type-options)" == nosniff ]] || missing+=("X-Content-Type-Options: nosniff")
      [[ "$(header referrer-policy)" == no-referrer ]] || missing+=("Referrer-Policy: no-referrer")
      [[ "$(header x-frame-options)" == DENY ]] || missing+=("X-Frame-Options: DENY")
      h="$(header content-security-policy)"
      if [[ -z "$h" ]]; then
        missing+=("Content-Security-Policy")
      else
        for d in "${CSP_REQUIRED[@]}"; do
          [[ "$h" == *"$d"* ]] || missing+=("CSP $d")
        done
        if [[ "$h" =~ script-src[^\;]*\'unsafe-(inline|eval)\' ]]; then missing+=("CSP script-src must not allow unsafe-inline/eval"); fi
      fi
      if ((${#missing[@]})); then fail APP-HEADERS "SPA response lacks: ${missing[*]}"
      else pass APP-HEADERS "security headers and CSP present on / (G13, WEB-3)"; fi
    fi
  fi

  if ! behind_access APP-API-401; then
    req GET "$APP" "$PATH_API"
    if [[ "$CODE" == "$EXPECT_UNAUTH" ]]; then pass APP-API-401 "GET $PATH_API without a session answers $CODE"
    else fail APP-API-401 "GET $PATH_API without a session answered $CODE, want $EXPECT_UNAUTH"; fi
  fi

  if ! behind_access APP-DEVICE-BLOCKED; then
    req POST "$APP" "$PATH_DEVICE_ON_APP"
    if [[ "$CODE" == "$EXPECT_WAF_BLOCK" ]]; then
      pass APP-DEVICE-BLOCKED "POST $PATH_DEVICE_ON_APP on $APP is blocked by the WAF ($CODE)"
    else
      fail APP-DEVICE-BLOCKED "POST $PATH_DEVICE_ON_APP on $APP answered $CODE, want $EXPECT_WAF_BLOCK (WAF rule 'App host never serves device API', infrastructure.md §5.4)"
    fi
  fi

  req GET "$APP" /healthz
  if [[ "$CODE" == "$EXPECT_HEALTHZ" ]]; then pass APP-HEALTHZ "GET /healthz answers $CODE"
  else fail APP-HEALTHZ "GET /healthz answered $CODE, want $EXPECT_HEALTHZ"; fi

  if ! behind_access APP-HEALTH; then
    for p in "${PATHS_APP_HEALTH[@]}"; do
      req GET "$APP" "$p"
      [[ "$CODE" == "$EXPECT_HEALTH_PUBLIC" ]] || bad+=("$p=$CODE")
    done
    if ((${#bad[@]})); then fail APP-HEALTH "health endpoints reachable on the public host, want $EXPECT_HEALTH_PUBLIC: ${bad[*]}"
    else pass APP-HEALTH "${PATHS_APP_HEALTH[*]} answer $EXPECT_HEALTH_PUBLIC on the public host"; fi
  fi

  # Cloudflare does not proxy port 8081, and the tunnel routes to the API's port 8080 only.
  args=()
  if [[ -n "$CONNECT_IP" ]]; then args+=(--resolve "$APP:$HEALTH_PORT:$CONNECT_IP"); fi
  state="$(probe "${args[@]}" "https://$APP:$HEALTH_PORT/health/ready")"
  case "$state" in
    open) fail APP-HEALTH-PORT "port $HEALTH_PORT on $APP is reachable (HTTP $PROBE_CODE)" ;;
    closed) pass APP-HEALTH-PORT "port $HEALTH_PORT on $APP is not reachable (refused or timed out)" ;;
    *) skip APP-HEALTH-PORT "port $HEALTH_PORT on $APP: no verdict (curl error, not a refusal or timeout)" ;;
  esac
}

# --- device ------------------------------------------------------------------------------------
check_device() {
  local p ua bad=()
  for p in "${PATHS_DEVICE_HOST_BLOCKED[@]}"; do
    req GET "$DEVICE" "$p"
    [[ "$CODE" == "$EXPECT_WAF_BLOCK" ]] || bad+=("$p=$CODE")
  done
  if ((${#bad[@]})); then fail DEV-BLOCKED "outside /device/v1/ on $DEVICE, want $EXPECT_WAF_BLOCK: ${bad[*]}"
  else pass DEV-BLOCKED "everything outside /device/v1/ on $DEVICE answers $EXPECT_WAF_BLOCK (${#PATHS_DEVICE_HOST_BLOCKED[@]} paths)"; fi

  bad=()
  for ua in "Signora-Agent/0 external-check" "Mozilla/5.0 (X11; Linux x86_64) external-check"; do
    req POST "$DEVICE" "$PATH_DEVICE_API" -A "$ua"
    [[ "$CODE" == "$EXPECT_UNAUTH" ]] || bad+=("UA '${ua%% *}' got $CODE")
    # Cloudflare marks a challenged response; Access redirects to its login.
    [[ -z "$(header cf-mitigated)" ]] || bad+=("cf-mitigated: $(header cf-mitigated)")
    if header location | grep -qi 'cloudflareaccess.com'; then bad+=("redirected to Cloudflare Access"); fi
    if grep -qiE 'just a moment|cf-challenge|Attention Required' "$BODY"; then bad+=("challenge page"); fi
  done
  if ((${#bad[@]})); then fail DEV-UNAUTH "POST $PATH_DEVICE_API without a token, want $EXPECT_UNAUTH and no challenge or Access: ${bad[*]}"
  else pass DEV-UNAUTH "POST $PATH_DEVICE_API without a token answers $EXPECT_UNAUTH; no challenge, no Access (agent and browser user agents)"; fi
}

# --- rate limit (opt-in) -----------------------------------------------------------------------
check_rate_limit() {
  local i ra
  if ((!RATE_LIMIT)); then skip RATE-LIMIT "opt-in: pass --rate-limit (locks this IP out for a short while)"; return; fi
  # An empty JSON object is rejected as invalid, so no pairing is stored; the limiter runs first.
  for ((i = 1; i <= RATE_LIMIT_MAX_REQUESTS; i++)); do
    req POST "$DEVICE" "$PATH_PAIRING" -H 'Content-Type: application/json' --data '{}'
    if [[ "$CODE" == "$EXPECT_RATE_LIMITED" ]]; then
      ra="$(header retry-after)"
      if [[ "$ra" =~ ^[0-9]+$ ]] && ((ra >= 1)); then
        pass RATE-LIMIT "request $i to $PATH_PAIRING answered $CODE with Retry-After: $ra (wait that long before another run)"
      else
        fail RATE-LIMIT "request $i answered $CODE but Retry-After is '${ra:-missing}' (api-spec.md §5)"
      fi
      return
    fi
    if [[ "$CODE" == 000 ]]; then fail RATE-LIMIT "request $i: no response"; return; fi
    if [[ "$CODE" == "$EXPECT_WAF_BLOCK" ]]; then
      fail RATE-LIMIT "request $i answered $CODE (WAF) before any $EXPECT_RATE_LIMITED; the app's limit was not seen"
      return
    fi
  done
  fail RATE-LIMIT "no $EXPECT_RATE_LIMITED after $RATE_LIMIT_MAX_REQUESTS requests (last: $CODE); the burst is 30 (api-spec.md §7)"
}

# --- origin ------------------------------------------------------------------------------------
check_origin() {
  local ip url state any errs host out open
  local nmap6=()
  if ((${#ORIGIN_IPS[@]} == 0)); then
    skip ORIGIN-HTTP "no --origin-ip given"
    skip ORIGIN-PORTS "no --origin-ip given"
    return
  fi
  if ((TEST_MODE && !TEST_TOOLS)); then
    skip ORIGIN-HTTP "test mode"
    skip ORIGIN-PORTS "test mode"
    return
  fi
  for ip in "${ORIGIN_IPS[@]}"; do
    host="$ip"
    nmap6=()
    if [[ "$ip" == *:* ]]; then host="[$ip]"; nmap6=(-6); fi
    any="" errs=""
    for url in "http://$host/" "https://$host/"; do
      state="$(probe "$url")"
      case "$state" in
        open) any+=" $url" ;;
        error) errs+=" $url" ;;
      esac
    done
    if [[ -n "$any" ]]; then fail ORIGIN-HTTP "$ip answers directly:$any"
    elif [[ -n "$errs" ]]; then skip ORIGIN-HTTP "$ip: no verdict for$errs (curl error, not a refusal or timeout)"
    else pass ORIGIN-HTTP "$ip refuses or drops ports 80 and 443"; fi

    if ! need nmap; then skip ORIGIN-PORTS "nmap is not installed (apt install nmap); $ip not scanned"; continue; fi
    out="$(nmap "${nmap6[@]}" -Pn -n -T4 "${NMAP_PACING[@]}" --host-timeout "$NMAP_HOST_TIMEOUT" -p "$NMAP_PORTS" --open -oG - "$ip" 2>/dev/null || true)"
    open="$(grep -o '[0-9]*/open/tcp' <<<"$out" | cut -d/ -f1 | tr '\n' ' ' || true)"
    if [[ -n "${open// /}" ]]; then fail ORIGIN-PORTS "$ip has open TCP ports: $open"
    elif grep -qE '^Host: .*Status: Up|^Host: .*Ports:|1 host up' <<<"$out"; then
      pass ORIGIN-PORTS "no open TCP port on $ip (ports $NMAP_PORTS, which include 5432, 8080 and 8081)"
    else skip ORIGIN-PORTS "nmap did not report $ip as scanned (host timeout or error); no verdict"; fi
  done
}

# --- media -------------------------------------------------------------------------------------
check_media() {
  local code stamp start exp now
  if [[ -z "$MEDIA_URL" ]]; then skip MEDIA-EXPIRED "no --media-url given"; return; fi
  # Refuse to call a still-valid URL "expired" (GNU date only; elsewhere the pre-check is skipped).
  if [[ "$MEDIA_URL" =~ X-Amz-Date=([0-9]{8})T([0-9]{6})Z ]]; then
    stamp="${BASH_REMATCH[1]:0:4}-${BASH_REMATCH[1]:4:2}-${BASH_REMATCH[1]:6:2} ${BASH_REMATCH[2]:0:2}:${BASH_REMATCH[2]:2:2}:${BASH_REMATCH[2]:4:2}"
    if [[ "$MEDIA_URL" =~ X-Amz-Expires=([0-9]+) ]] && start="$(date -u -d "$stamp" +%s 2>/dev/null)"; then
      exp="${BASH_REMATCH[1]}"
      now="$(date -u +%s)"
      if ((now < start + exp)); then
        skip MEDIA-EXPIRED "the URL has not expired yet (${start}+${exp}s); run again later"
        return
      fi
    fi
  fi
  code="$(curl -sS --max-time "$CURL_TIMEOUT" -o /dev/null -w '%{http_code}' "$MEDIA_URL" 2>/dev/null)" || code=000
  if [[ "$code" == "$EXPECT_MEDIA_EXPIRED" ]]; then pass MEDIA-EXPIRED "expired presigned GET answers $code"
  else fail MEDIA-EXPIRED "expired presigned GET answered $code, want $EXPECT_MEDIA_EXPIRED"; fi
}

# --- self-test ---------------------------------------------------------------------------------
self_test() {
  local ip wrong=0
  for ip in 104.21.0.1 172.67.1.1 188.114.97.3 2606:4700::1111; do
    is_cloudflare "$ip" || { echo "self-test: $ip should be Cloudflare"; wrong=1; }
  done
  for ip in 8.8.8.8 192.168.1.1 93.184.216.34 2001:4860:4860::8888; do
    ! is_cloudflare "$ip" || { echo "self-test: $ip should not be Cloudflare"; wrong=1; }
  done
  if ((wrong)); then exit 1; fi
  echo "self-test OK"
  exit 0
}
if ((SELF_TEST)); then self_test; fi

# --- run ---------------------------------------------------------------------------------------
if ! need curl; then echo "curl is required" >&2; exit 2; fi
mode=""
if ((TEST_MODE)); then mode=" (TEST MODE via $CONNECT_IP:$PORT)"; fi
echo "External check: app=$APP device=$DEVICE$mode"
echo "Run it from outside the house and the host's network (a Codespace)."
echo
check_dns DNS-APP "$APP"
check_dns DNS-DEV "$DEVICE"
check_tls TLS-APP "$APP"
check_tls TLS-DEV "$DEVICE"
detect_access
check_app
check_device
check_origin
check_media
check_rate_limit

echo
echo "Spec §19 Security"
for i in "${!SPEC_ITEMS[@]}"; do
  worst="" parts=() skipped=0
  for id in ${SPEC_CHECKS[$i]}; do
    s="${STATUS[$id]:-SKIP}"
    parts+=("$id=$s")
    case "$s" in
      FAIL) worst=FAIL ;;
      PASS) [[ "$worst" == FAIL ]] || worst=PASS ;;
      SKIP) skipped=1; [[ -n "$worst" ]] || worst=SKIP ;;
    esac
  done
  if [[ -z "$worst" ]]; then worst="EVIDENCE ONLY"
  elif [[ "$worst" == PASS ]] && ((skipped)); then worst="PASS, some checks skipped"; fi
  printf '%s\n  [%s] %s\n' "${SPEC_ITEMS[$i]}" "$worst" "${parts[*]:-no external check}"
  echo "  evidence elsewhere: ${SPEC_EVIDENCE[$i]}"
done
echo
echo "Also checked, not a §19 item: APP-HEADERS (WEB-3, G13), RATE-LIMIT (PAIR-7, G1; opt-in), DNS/TLS/HSTS per host."
echo "Result: $PASSES passed, $FAILS failed, $SKIPS skipped"
if ((SKIPS)); then echo "Skipped checks are NOT verified; see the SKIP reasons above."; fi
if ((FAILS)); then exit 1; fi
exit 0
