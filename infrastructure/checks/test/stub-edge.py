"""A local stand-in for the Cloudflare edge plus the API, to exercise external-check.sh.

It answers like the real stack (infrastructure.md section 5.4, api-spec.md sections 2 and 7) by Host
header: the app host serves a page with the security headers, /healthz and 401 on /api/v1; the device
host answers 401 on /device/v1/check-in, rate-limits pairing like the app (burst 30, 1 per 30 s,
429 with Retry-After) and returns 403 for everything else, as the WAF does.

With STUB_ACCESS=1 the app host behaves as with Cloudflare Access in front: everything but /healthz
redirects to cloudflareaccess.com unless CF-Access-Client-Id/Secret equal STUB_TOKEN_ID/STUB_TOKEN_SECRET.
Every request that carries the Id header on another host is appended to STUB_LEAK_LOG.

Not part of the product and not run in CI. With STUB_BREAK=1 it answers wrongly in a few places, to
show the script failing:  python3 stub-edge.py PORT CERT KEY APP_HOST DEVICE_HOST
"""

import http.server
import os
import ssl
import sys
import time

PORT, CERT, KEY, APP_HOST, DEVICE_HOST = int(sys.argv[1]), sys.argv[2], sys.argv[3], sys.argv[4], sys.argv[5]
BREAK = os.environ.get("STUB_BREAK") == "1"
CSP = (
    "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' blob:; "
    "media-src 'self' blob:; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self' https://idp.test"
)
ACCESS = os.environ.get("STUB_ACCESS") == "1"
REJECT = os.environ.get("STUB_ACCESS_REJECT")  # 401 or 403: Access answers a wrong token like this
TOKEN = (os.environ.get("STUB_TOKEN_ID"), os.environ.get("STUB_TOKEN_SECRET"))
LEAK_LOG = os.environ.get("STUB_LEAK_LOG")
tokens = 30.0
last = time.monotonic()


class Handler(http.server.BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, *_):
        pass

    def reply(self, code, body=b"", headers=None):
        self.send_response(code)
        for name, value in (headers or {}).items():
            self.send_header(name, value)
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        if self.command != "HEAD":
            self.wfile.write(body)

    def handle_any(self):
        global tokens, last
        host = (self.headers.get("Host") or "").split(":")[0]
        path = self.path.split("?")[0]
        length = int(self.headers.get("Content-Length") or 0)
        if length:
            self.rfile.read(length)
        if LEAK_LOG and host != APP_HOST and (self.headers.get("CF-Access-Client-Id") or self.headers.get("CF-Access-Client-Secret")):
            with open(LEAK_LOG, "a") as log:
                log.write(f"{host}{path}\n")
        if host == APP_HOST:
            sent = (self.headers.get("CF-Access-Client-Id"), self.headers.get("CF-Access-Client-Secret"))
            if REJECT and path != "/healthz" and sent != TOKEN:
                return self.reply(int(REJECT), b"denied", {"cf-access-domain": "team.cloudflareaccess.com"})
            if ACCESS and path != "/healthz" and sent != TOKEN:
                return self.reply(302, b"", {"Location": "https://team.cloudflareaccess.com/cdn-cgi/access/login/" + host})
            if path == "/":
                headers = {"Content-Type": "text/html", "X-Content-Type-Options": "nosniff",
                           "Referrer-Policy": "no-referrer", "X-Frame-Options": "DENY"}
                if not BREAK:
                    headers["Content-Security-Policy"] = CSP
                return self.reply(200, b"<html></html>", headers)
            if path == "/healthz":
                return self.reply(500 if BREAK else 200, b"ok")
            if path.startswith("/api/"):
                return self.reply(401, b"{}")
            if path.startswith("/device/"):
                return self.reply(403, b"blocked")
            return self.reply(404)
        if host == DEVICE_HOST:
            if path == "/device/v1/check-in":
                return self.reply(401, b"{}")
            if path == "/device/v1/pairing":
                now = time.monotonic()
                tokens = min(30.0, tokens + (now - last) / 30)
                last = now
                if BREAK:
                    return self.reply(400, b"{}")
                if tokens < 1:
                    return self.reply(429, b"{}", {"Retry-After": "30"})
                tokens -= 1
                return self.reply(400, b"{}")
            return self.reply(200 if BREAK and path == "/" else 403, b"blocked")
        return self.reply(404)

    do_GET = do_POST = do_HEAD = handle_any


server = http.server.ThreadingHTTPServer(("127.0.0.1", PORT), Handler)
context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
context.load_cert_chain(CERT, KEY)
server.socket = context.wrap_socket(server.socket, server_side=True)
server.serve_forever()
