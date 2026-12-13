"""Talks to the NX MCP host add-in over loopback TCP.

The host writes a descriptor (port + token) to <state_dir>/bridge.json when it starts. Each
call opens a connection, sends one JSON line {"token","method","params","timeout"} and reads
one JSON line back. The descriptor is re-read on every call, so NX can restart freely.
"""

from __future__ import annotations

import json
import os
import socket
from pathlib import Path
from typing import Any


def state_dir() -> Path:
    return Path(os.environ.get("NXMCP_STATE_DIR") or Path.home() / ".nxmcp")


class NXError(Exception):
    """An error reported by the host (or the transport), with a stable code."""

    def __init__(self, code: str, message: str, **extra: Any) -> None:
        super().__init__(message)
        self.code = code
        self.message = message
        self.extra = extra

    def as_dict(self) -> dict[str, Any]:
        d = {"code": self.code, "message": self.message}
        d.update({k: v for k, v in self.extra.items() if v is not None})
        return d


def _descriptor() -> dict[str, Any]:
    path = state_dir() / "bridge.json"
    try:
        return json.loads(path.read_text(encoding="utf-8-sig"))
    except FileNotFoundError:
        raise NXError(
            "NX_NOT_CONNECTED",
            "The NX MCP host is not running.",
            hint="Start NX (the host loads from its startup folder) or load "
            "NxMcpHost.dll with File > Execute > NX Open (Ctrl+U).",
            execution_state="not_started",
        ) from None
    except (OSError, ValueError) as e:
        raise NXError("NX_NOT_CONNECTED", f"Cannot read {path}: {e}", execution_state="not_started") from None


def call(method: str, params: dict[str, Any] | None = None, timeout: float = 600) -> Any:
    d = _descriptor()
    request = {"token": d["token"], "method": method, "params": params or {}, "timeout": int(timeout)}
    data = (json.dumps(request, ensure_ascii=False) + "\n").encode("utf-8")
    try:
        sock = socket.create_connection((d.get("host", "127.0.0.1"), int(d["port"])), timeout=10)
    except OSError as e:
        raise NXError(
            "NX_NOT_CONNECTED",
            f"NX MCP host is not reachable on port {d.get('port')} ({e}).",
            hint="NX may have been closed or restarted without the host. Start NX / load NxMcpHost.dll.",
            execution_state="not_started",
        ) from None
    try:
        sock.sendall(data)
        sock.settimeout(timeout + 30)
        chunks = []
        while True:
            chunk = sock.recv(1 << 20)
            if not chunk:
                break
            chunks.append(chunk)
            if chunk.endswith(b"\n"):
                break
    except socket.timeout:
        raise NXError(
            "TIMEOUT",
            f"No answer from NX after {timeout + 30:.0f} s.",
            hint="Do not replay the call: inspect the model first.",
            execution_state="unknown",
        ) from None
    except OSError as e:
        raise NXError("CONNECTION_LOST", f"Connection to NX lost: {e}", execution_state="unknown") from None
    finally:
        sock.close()
    raw = b"".join(chunks).decode("utf-8").strip()
    if not raw:
        raise NXError("CONNECTION_LOST", "NX closed the connection without an answer.", execution_state="unknown")
    response = json.loads(raw)
    if response.get("ok"):
        return response.get("result")
    err = response.get("error") or {}
    raise NXError(
        err.get("code", "ERROR"),
        err.get("message", "unknown error"),
        hint=err.get("hint"),
        details=err.get("details"),
        where=err.get("where"),
        nx_error_code=err.get("nx_error_code"),
        execution_state=err.get("execution_state"),
    )


if __name__ == "__main__":
    # CLI for testing: python -m nxmcp.client <method> '<json params>'
    import sys

    m = sys.argv[1]
    prm = json.loads(sys.argv[2]) if len(sys.argv) > 2 else {}
    try:
        print(json.dumps(call(m, prm), indent=1, ensure_ascii=False))
    except NXError as e:
        print(json.dumps({"error": e.as_dict()}, indent=1, ensure_ascii=False))
        sys.exit(1)
