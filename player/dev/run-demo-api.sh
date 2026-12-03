#!/usr/bin/env bash
# Runs the API for a watched demo with a development Pi (issue #49). Two listeners:
#   - the app host (SPA, /api/v1, /auth) on 127.0.0.1:5080, published to the tailnet over HTTPS
#     by `tailscale serve`, together with the mock IdP. Secure cookies need HTTPS, and the mock
#     IdP lets anyone sign in as the owner, so neither may be reachable from the LAN or internet.
#   - the device host on <lan-ip>:5081 for the Pi, plain http (allow_insecure_http on the Pi).
#     In Development the API also accepts `localhost` as both hosts, so this listener answers
#     app routes to a request that sends `Host: localhost`: open the firewall for the Pi's
#     address only, and close it again after the demo.
# This is a development-only exception to "only Cloudflare Tunnel exposes the app".
#
#   player/dev/run-demo-api.sh <tailnet-host> <lan-ip>
#   player/dev/run-demo-api.sh prime.example.ts.net 192.168.50.243
#
# Needs the dev stack (docker-compose.dev.yml) with a migrated database, and `tailscale serve`
# rights (`sudo tailscale set --operator=$USER`). Stop with Ctrl+C; the serve config is removed.
set -euo pipefail

if [ $# -ne 2 ]; then
  sed -n '2,13p' "$0" >&2
  exit 2
fi
tailnet=$1 lan=$2
repo=$(cd "$(dirname "$0")/../.." && pwd)

set -a
# shellcheck disable=SC1091
[ -f "$repo/.env" ] && . "$repo/.env"
set +a

(cd "$repo/apps/web" && npm run build --silent)

# Only these two entries are removed again; other serve config on this machine is left alone.
trap 'tailscale serve --https=443 off >/dev/null 2>&1; tailscale serve --https=8443 off >/dev/null 2>&1' EXIT
tailscale serve --bg --https=443 http://127.0.0.1:5080
tailscale serve --bg --https=8443 http://127.0.0.1:8090

ASPNETCORE_ENVIRONMENT=Development \
ASPNETCORE_WEBROOT="$repo/apps/web/dist" \
Urls="http://127.0.0.1:5080;http://$lan:5081;http://localhost:8081" \
ConnectionStrings__Signora="Host=localhost;Port=${POSTGRES_PORT:-5432};Database=signora;Username=signora_app;Password=signora_app_dev" \
Signora__Hosts__App="$tailnet" \
Signora__Hosts__Device="$lan:5081" \
Signora__PublicAppUrl="https://$tailnet" \
Oidc__Authority="https://$tailnet:8443/default" \
  dotnet run --project "$repo/apps/api/Signora.Api" --no-launch-profile
