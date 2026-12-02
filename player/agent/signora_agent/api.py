"""The device API client (api-spec.md §8, sync-protocol.md §2).

Errors are problem details whose `code` says what happened. Callers decide what each means; this
module only maps transport failures to `Unreachable` and non-2xx responses to `ApiError`. The
bearer token goes into one header and nowhere else: not into exceptions, not into logs (TOK-5).
"""

import contextlib
import json
import logging
from collections.abc import AsyncIterator
from dataclasses import dataclass
from datetime import UTC, datetime
from email.utils import parsedate_to_datetime
from typing import Any

import httpx

from signora_agent.watchdog import busy

log = logging.getLogger(__name__)

PAIRING = "/device/v1/pairing"
CHALLENGE = "/device/v1/token/challenge"
TOKEN = "/device/v1/token"
CHECK_IN = "/device/v1/check-in"
MEDIA_URLS = "/device/v1/media-urls"
SYNC_STATUS = "/device/v1/sync-status"
LOGS = "/device/v1/logs"

RETRYABLE = frozenset({429, 502, 503, 504})
# A Retry-After is honoured, up to an hour.
MAX_RETRY_AFTER = 3600.0


UPLOAD_CHUNK = 64 * 1024


async def _chunks(content: bytes) -> AsyncIterator[bytes]:
    for start in range(0, len(content), UPLOAD_CHUNK):
        yield content[start : start + UPLOAD_CHUNK]


class Unreachable(Exception):
    """A network, DNS, TLS or timeout error: the request may not have reached the server."""


class ApiError(Exception):
    def __init__(self, status: int, code: str, retry_after: float | None = None) -> None:
        super().__init__(f"{status} {code}")
        self.status = status
        self.code = code
        self.retry_after = retry_after

    @property
    def retryable(self) -> bool:
        return self.status in RETRYABLE

    @property
    def revoked(self) -> bool:
        """The one response that wipes the device (sync-protocol.md §3.4)."""
        return self.status == 403 and self.code == "device_revoked"


def invalid_response(what: str) -> ApiError:
    return ApiError(200, f"invalid_response: {what}")


@dataclass(frozen=True)
class Blob:
    """A `GET` answer: the exact body bytes and the ETag header as sent (`304` has no body)."""

    status: int
    body: bytes
    etag: str | None


@dataclass(frozen=True)
class Reply:
    status: int
    body: dict[str, Any]
    date: datetime | None  # the response's Date header: the server's clock


class DeviceApi:
    def __init__(
        self, base_url: str, user_agent: str, transport: httpx.AsyncBaseTransport | None = None
    ) -> None:
        self._client = httpx.AsyncClient(
            base_url=base_url,
            headers={"User-Agent": user_agent, "Accept": "application/json"},
            # sync-protocol.md §2: connect 10 s, read 30 s for API calls
            timeout=httpx.Timeout(30.0, connect=10.0),
            follow_redirects=False,
            transport=transport,
        )

    async def aclose(self) -> None:
        await self._client.aclose()

    async def post(
        self, path: str, body: dict[str, Any] | None = None, *, token: str | None = None
    ) -> Reply:
        headers: dict[str, str] = {}
        content = None
        if body is not None:
            # Uncompressed: the server decompresses nothing a device sends (sync-protocol.md §2).
            content = json.dumps(body, separators=(",", ":")).encode()
            headers["Content-Type"] = "application/json"
        return await self._post(path, content, headers, None, token)

    async def post_gzip(
        self, path: str, content: bytes, *, params: dict[str, str], token: str
    ) -> Reply:
        """A gzip body, as `POST /logs` takes it (api-spec.md §8.7). The body goes out in chunks
        with a `Content-Length`, so httpx's write timeout applies to each chunk (a stalled
        connection fails; a slow one that keeps moving does not). The caller sets the overall
        limit, and the request is not counted by the watchdog (it can legitimately take minutes)."""
        headers = {"Content-Type": "application/gzip", "Content-Length": str(len(content))}
        return await self._post(path, _chunks(content), headers, params, token, watched=False)

    async def _post(
        self,
        path: str,
        content: "bytes | AsyncIterator[bytes] | None",
        headers: dict[str, str],
        params: dict[str, str] | None,
        token: str | None,
        *,
        watched: bool = True,
    ) -> Reply:
        if token is not None:
            headers["Authorization"] = f"Bearer {token}"
        try:
            with busy(path) if watched else contextlib.nullcontext():
                response = await self._client.post(
                    path, content=content, headers=headers, params=params
                )
        except httpx.HTTPError as error:
            raise Unreachable(f"{path}: {type(error).__name__}") from None
        date = _http_date(response.headers.get("Date"))
        if response.is_success:
            return Reply(response.status_code, _json_object(response) or {}, date)
        problem = _json_object(response) or {}
        code = problem.get("code")
        raise ApiError(
            response.status_code,
            code if isinstance(code, str) else "unknown",
            _retry_after(response.headers.get("Retry-After"), date),
        )

    async def get(
        self,
        path: str,
        *,
        token: str,
        max_bytes: int,
        if_none_match: str | None = None,
    ) -> Blob:
        """`GET` with the body kept as exact bytes (a manifest is hashed as received). A body over
        `max_bytes` is refused while it streams in. `304` is a result, not an error."""
        headers = {"Authorization": f"Bearer {token}", "Accept": "application/json"}
        if if_none_match is not None:
            headers["If-None-Match"] = f'"{if_none_match}"'
        try:
            with busy(path):
                async with self._client.stream("GET", path, headers=headers) as response:
                    if response.status_code == 304:
                        return Blob(304, b"", response.headers.get("ETag"))
                    body = bytearray()
                    async for chunk in response.aiter_bytes():
                        body += chunk
                        if len(body) > max_bytes:
                            raise invalid_response("body too large")
        except httpx.HTTPError as error:
            raise Unreachable(f"{path}: {type(error).__name__}") from None
        date = _http_date(response.headers.get("Date"))
        if response.is_success:
            return Blob(response.status_code, bytes(body), response.headers.get("ETag"))
        problem = _json_object_from(bytes(body)) or {}
        code = problem.get("code")
        raise ApiError(
            response.status_code,
            code if isinstance(code, str) else "unknown",
            _retry_after(response.headers.get("Retry-After"), date),
        )


def _json_object_from(content: bytes) -> dict[str, Any] | None:
    try:
        value = json.loads(content)
    except ValueError:
        return None
    return value if isinstance(value, dict) else None


def _json_object(response: httpx.Response) -> dict[str, Any] | None:
    if not response.content:
        return None
    try:
        value = response.json()
    except ValueError:
        return None
    return value if isinstance(value, dict) else None


def _http_date(value: str | None) -> datetime | None:
    if not value:
        return None
    try:
        parsed = parsedate_to_datetime(value)
    except (TypeError, ValueError):
        return None
    return parsed if parsed.tzinfo else parsed.replace(tzinfo=UTC)


def _retry_after(value: str | None, date: datetime | None) -> float | None:
    """Delay-seconds, or an HTTP date measured against the response's own Date (never the device
    clock, which may be wrong)."""
    if not value:
        return None
    value = value.strip()
    if value.isascii() and value.isdigit():  # not `²`, which isdigit() accepts
        seconds = float(value)
    else:
        at = _http_date(value)
        if at is None or date is None:
            return None
        seconds = (at - date).total_seconds()
    return min(max(seconds, 0.0), MAX_RETRY_AFTER)
