"""
shared/protocol.py
------------------
Canonical definitions for the Agent <-> Service wire protocol.

Binary frame message (Agent → Service):
    [4 bytes big-endian: JSON header length]
    [N bytes: UTF-8 JSON header]
    [remaining bytes: raw JPEG image data]

JSON command message (Service → Agent):
    Plain UTF-8 JSON text frame.
"""

from __future__ import annotations

import json
import struct
import time
from dataclasses import asdict, dataclass, field
from enum import Enum
from typing import Any


# ── Message types ──────────────────────────────────────────────────────────────

class MsgType(str, Enum):
    FRAME   = "frame"    # Agent → Service: screen frame
    ACTION  = "action"   # Service → Agent: action to execute
    STATUS  = "status"   # Service → Agent: informational status
    TEACH_MODE = "teach_mode"   # Service → Agent: toggle input capture
    USER_INPUT = "user_input"   # Agent → Service: captured manual input
    ACK     = "ack"      # Agent → Service: action acknowledgement
    ERROR   = "error"    # Either direction: error report


# ── Action types ───────────────────────────────────────────────────────────────

class ActionType(str, Enum):
    CLICK      = "click"       # Mouse click at normalised (x, y)
    MOVE       = "move"        # Move mouse to normalised (x, y)
    KEYPRESS   = "keypress"    # Press and release a key
    KEY_DOWN   = "key_down"    # Hold a key down
    KEY_UP     = "key_up"      # Release a held key
    WAIT       = "wait"        # Pause execution
    SCROLL     = "scroll"      # Scroll wheel
    NOOP       = "noop"        # Explicit no-operation


# ── Wire-level dataclasses ─────────────────────────────────────────────────────

@dataclass
class FrameHeader:
    """Metadata prepended to each binary frame message."""
    type: str         = MsgType.FRAME
    timestamp: float  = field(default_factory=time.monotonic)
    width: int        = 0
    height: int       = 0
    format: str       = "jpeg"     # "jpeg" | "png"
    quality: int      = 80
    frame_id: int     = 0


@dataclass
class ActionCommand:
    """
    A single action the agent must execute.

    Mouse coordinates (x, y) are *normalised* to [0.0, 1.0] relative to the
    captured region – never absolute pixel values.  The agent converts them
    at execution time.
    """
    type: str       = MsgType.ACTION
    action: str     = ActionType.NOOP
    x: float        = 0.0      # normalised horizontal position
    y: float        = 0.0      # normalised vertical position
    button: str     = "left"   # "left" | "right" | "middle"
    key: str        = ""       # key name (pynput notation, e.g. "f", "esc")
    duration: float = 0.05     # seconds – hold time for keys / mouse
    dx: int         = 0        # scroll delta (positive = up)
    frame_id: int   = 0        # echoed from triggering frame


@dataclass
class StatusMessage:
    type: str        = MsgType.STATUS
    state: str       = ""
    message: str     = ""
    timestamp: float = field(default_factory=time.monotonic)


@dataclass
class TeachModeCommand:
    type: str        = MsgType.TEACH_MODE
    enabled: bool    = False
    state: str       = ""
    timestamp: float = field(default_factory=time.monotonic)


@dataclass
class UserInputMessage:
    """
    Manual user input captured by the agent while teach mode is enabled.

    Shape is intentionally close to ActionCommand so the service can convert
    recorded inputs into entry_actions with minimal transformation.
    """
    type: str        = MsgType.USER_INPUT
    action: str      = ActionType.NOOP
    x: float         = 0.0
    y: float         = 0.0
    button: str      = "left"
    key: str         = ""
    duration: float  = 0.05
    dx: int          = 0
    timestamp: float = field(default_factory=time.monotonic)


@dataclass
class AckMessage:
    type: str        = MsgType.ACK
    frame_id: int    = 0
    action: str      = ""
    success: bool    = True
    timestamp: float = field(default_factory=time.monotonic)


@dataclass
class ErrorMessage:
    type: str        = MsgType.ERROR
    code: str        = ""
    message: str     = ""
    timestamp: float = field(default_factory=time.monotonic)


# ── Encode / decode helpers ────────────────────────────────────────────────────

_HEADER_STRUCT = struct.Struct(">I")   # 4-byte big-endian unsigned int


def encode_frame(header: FrameHeader, jpeg_bytes: bytes) -> bytes:
    """Pack a FrameHeader + JPEG bytes into a single binary WebSocket message."""
    meta = json.dumps(asdict(header)).encode()
    return _HEADER_STRUCT.pack(len(meta)) + meta + jpeg_bytes


def decode_frame(data: bytes) -> tuple[FrameHeader, bytes]:
    """Unpack a binary WebSocket message into (FrameHeader, jpeg_bytes)."""
    (meta_len,) = _HEADER_STRUCT.unpack_from(data, 0)
    offset = _HEADER_STRUCT.size
    meta = json.loads(data[offset : offset + meta_len])
    image = data[offset + meta_len :]
    return FrameHeader(**meta), image


def encode_command(
    cmd: ActionCommand | StatusMessage | ErrorMessage | TeachModeCommand | UserInputMessage
) -> str:
    """Serialise any command/status message to a JSON string."""
    return json.dumps(asdict(cmd), allow_nan=False)


def decode_command(raw: str) -> dict[str, Any]:
    """Deserialise a JSON string from the service into a plain dict."""
    return json.loads(raw)
