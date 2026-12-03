"""The device key and identity (sync-protocol.md §3.1), and the wipe after revocation (§3.4).

The private key lives only in `identity/device_key.pem` (PKCS#8, mode 0600) and in this
process's memory. It is never logged, uploaded or put in an exception message.
"""

import base64
import hashlib
import json
import logging
import shutil
from datetime import datetime
from pathlib import Path
from uuid import UUID

from cryptography.exceptions import UnsupportedAlgorithm
from cryptography.hazmat.primitives import serialization
from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PrivateKey

from signora_common.fs import atomic_write, fsync_dir

log = logging.getLogger(__name__)

KEY_FILE = "device_key.pem"
DEVICE_FILE = "device.json"
TOKEN_MESSAGE_PREFIX = "signora-device-token-v1"


def b64url(data: bytes) -> str:
    """Unpadded base64url, as the server sends it (api-spec.md §8.1)."""
    return base64.urlsafe_b64encode(data).rstrip(b"=").decode()


class Identity:
    def __init__(self, key: Ed25519PrivateKey) -> None:
        self._key = key
        self.public_key = key.public_key().public_bytes(
            serialization.Encoding.Raw, serialization.PublicFormat.Raw
        )
        self.fingerprint = hashlib.sha256(self.public_key).hexdigest()

    def __repr__(self) -> str:
        return f"Identity(fingerprint={self.fingerprint})"

    def token_signature(self, challenge_id: UUID, nonce: str) -> str:
        """Signs the token exchange's domain-separated message (sync-protocol.md §3.3, TOK-2):
        `nonce` exactly as received, the challenge ID in canonical lowercase form."""
        message = f"{TOKEN_MESSAGE_PREFIX}\n{challenge_id}\n{nonce}\n{self.fingerprint}"
        return b64url(self._key.sign(message.encode()))


def load_or_create(identity_dir: Path) -> tuple[Identity, bool]:
    """The device key, generated on first boot. Returns the identity and whether it is new."""
    identity_dir.mkdir(mode=0o700, parents=True, exist_ok=True)
    identity_dir.chmod(0o700)
    path = identity_dir / KEY_FILE
    try:
        pem = path.read_bytes()
    except FileNotFoundError:
        pem = None
    # Any other OSError (EIO, EACCES) propagates: systemd restarts the agent and it tries again.
    # Replacing the key on a transient error would lose the device's identity for good.
    key = None
    if pem is not None:
        try:
            key = serialization.load_pem_private_key(pem, password=None)
        except (ValueError, TypeError, UnsupportedAlgorithm) as error:
            # atomic_write leaves either no key or a whole one, so this is a damaged card. The
            # old key is unusable either way: a new one pairs as a new device.
            log.error(
                "the device key is unreadable (%s); generating a new one", type(error).__name__
            )
    if key is not None:
        if isinstance(key, Ed25519PrivateKey):
            return Identity(key), False
        log.error("the device key is not Ed25519; generating a new one")
    key = Ed25519PrivateKey.generate()
    pem = key.private_bytes(
        serialization.Encoding.PEM, serialization.PrivateFormat.PKCS8, serialization.NoEncryption()
    )
    atomic_write(path, pem, mode=0o600)
    identity = Identity(key)
    log.info("generated a new device key %s", identity.fingerprint)
    return identity, True


def record_device(
    identity_dir: Path, device_id: UUID, organization_id: UUID, identity: Identity, now: datetime
) -> None:
    """Writes `identity/device.json` (player-spec.md §4) unless it already names this device."""
    path = identity_dir / DEVICE_FILE
    try:
        current = json.loads(path.read_bytes())
    except (OSError, ValueError):
        current = None
    if (
        isinstance(current, dict)
        and current.get("deviceId") == str(device_id)
        and current.get("keyFingerprint") == identity.fingerprint
    ):
        return
    record = {
        "deviceId": str(device_id),
        "organizationId": str(organization_id),
        "keyFingerprint": identity.fingerprint,
        "pairedAt": now.isoformat().replace("+00:00", "Z"),
    }
    atomic_write(path, json.dumps(record).encode(), mode=0o600)
    log.info("paired as device %s", device_id)


# Wiped on 403 device_revoked (sync-protocol.md §3.4, security.md PHYS-5). `identity/` goes
# last: should power fail mid-wipe, the old key is still there, the next start gets 403 again
# and finishes the wipe. Deleting the key first could leave the cache behind for good.
WIPED = ("state", "deployments", "cache", "active", "previous", "identity")


def wipe(data_dir: Path) -> None:
    for name in WIPED:
        path = data_dir / name
        if path.is_symlink() or path.is_file():
            path.unlink()
        elif path.is_dir():
            shutil.rmtree(path)
    fsync_dir(data_dir)
