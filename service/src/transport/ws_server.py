"""
service/src/transport/ws_server.py
------------------------------------
Async WebSocket server.  Accepts one agent connection at a time.

Message flow
------------
  Agent → Service : binary frame  [4B header-len][JSON header][JPEG bytes]
  Service → Agent : text JSON      ActionCommand

Metrics exposed (simple in-process counters, extend with prometheus_client):
  frames_received, frames_dropped, actions_sent, decode_errors
"""

from __future__ import annotations

import asyncio
import json
import logging
import time
from collections.abc import Callable, Coroutine
from typing import Any

import numpy as np
import websockets
from websockets.server import ServerConnection

from shared.protocol import (
    ActionCommand,
    MsgType,
    StatusMessage,
    decode_command,
    decode_frame,
    encode_command,
)

log = logging.getLogger(__name__)

# Type alias for the frame handler coroutine
FrameHandler = Callable[
    [np.ndarray, int],                # (frame_bgr, frame_id)
    Coroutine[Any, Any, list[dict]],  # → list of action dicts
]
TextHandler = Callable[[dict[str, Any]], Coroutine[Any, Any, None] | None]


class Metrics:
    """Lightweight in-process counters.  Swap for prometheus_client if needed."""
    frames_received: int = 0
    frames_dropped:  int = 0
    actions_sent:    int = 0
    decode_errors:   int = 0
    last_fps:        float = 0.0

    def __repr__(self) -> str:
        return (
            f"rx={self.frames_received} drop={self.frames_dropped} "
            f"tx={self.actions_sent} err={self.decode_errors} fps={self.last_fps:.1f}"
        )


class WsServer:
    """
    WebSocket server that accepts frames from the C# agent, invokes the
    frame handler, and sends back action commands.

    Usage
    -----
        server = WsServer(host="0.0.0.0", port=8765, on_frame=process_frame)
        await server.serve()   # blocks forever (run inside asyncio.run)
    """

    def __init__(
        self,
        host:       str,
        port:       int,
        on_frame:   FrameHandler,
        on_text:    TextHandler | None = None,
        max_queue:  int = 2,    # drop frames if the handler falls behind
    ) -> None:
        self._host     = host
        self._port     = port
        self._on_frame = on_frame
        self._on_text  = on_text
        self._max_q    = max_queue
        self.metrics   = Metrics()
        self._send_lock = asyncio.Lock()
        self._active_ws: ServerConnection | None = None

    async def serve(self) -> None:
        log.info("WebSocket server listening on ws://%s:%d", self._host, self._port)
        # Important for this project: frame decode + OpenCV matching can cause
        # short event-loop stalls. If the built-in ping timeout is enabled, the
        # server may close a healthy local agent connection during CPU spikes.
        # We keep ping_interval for keepalive, but disable ping_timeout.
        async with websockets.serve(
            self._handler,
            self._host,
            self._port,
            max_size          = 10 * 1024 * 1024,  # 10 MB max message
            ping_interval     = 20,
            ping_timeout      = None,
            compression       = None,  # JPEG is already compressed
        ):
            await asyncio.Future()   # run forever

    # ── Connection handler ─────────────────────────────────────────────────────

    async def _handler(self, ws: ServerConnection) -> None:
        peer = ws.remote_address
        log.info("Agent connected from %s", peer)
        self._active_ws = ws

        # Status handshake
        await self._send_status(ws, "connected", "Agent connected.")

        # Simple frame-rate tracking
        fps_window: list[float] = []
        queue: asyncio.Queue[tuple[bytes, int]] = asyncio.Queue(maxsize=self._max_q)

        # Background task: process queued frames and send actions
        processor = asyncio.create_task(self._process_loop(ws, queue))

        try:
            async for raw_msg in ws:
                if isinstance(raw_msg, str):
                    await self._handle_text_frame(raw_msg)
                    continue

                self.metrics.frames_received += 1

                # FPS estimation
                now = time.monotonic()
                fps_window.append(now)
                fps_window = [t for t in fps_window if now - t < 1.0]
                self.metrics.last_fps = len(fps_window)

                # Decode frame header
                try:
                    header, jpeg_bytes = decode_frame(raw_msg)
                except Exception as exc:
                    self.metrics.decode_errors += 1
                    log.warning("Frame decode error: %s", exc)
                    continue

                # Decode JPEG → BGR ndarray
                try:
                    frame_bgr = _jpeg_to_bgr(jpeg_bytes)
                except Exception as exc:
                    self.metrics.decode_errors += 1
                    log.warning("JPEG decode error: %s", exc)
                    continue

                # Keep the freshest frame when the handler is behind:
                # drop the oldest queued frame instead of dropping the new one.
                if queue.full():
                    try:
                        _old_frame, _old_id = queue.get_nowait()
                        queue.task_done()
                        self.metrics.frames_dropped += 1
                        log.debug(
                            "Queue full — dropping stale frame %d, keeping latest %d",
                            _old_id,
                            header.frame_id,
                        )
                    except asyncio.QueueEmpty:
                        # Raced with the processor; proceed with a normal put below.
                        pass

                await queue.put((frame_bgr, header.frame_id))

        except websockets.exceptions.ConnectionClosed as exc:
            log.info(
                "Agent disconnected from %s (code=%s reason=%s)",
                peer,
                getattr(exc, "code", "?"),
                getattr(exc, "reason", ""),
            )
        finally:
            if self._active_ws is ws:
                self._active_ws = None
            processor.cancel()
            try:
                await processor
            except (asyncio.CancelledError, websockets.exceptions.ConnectionClosed):
                pass

    async def _process_loop(
        self,
        ws:    ServerConnection,
        queue: asyncio.Queue,
    ) -> None:
        """Dequeue frames, run the handler, send resulting actions."""
        while True:
            frame_bgr, frame_id = await queue.get()

            try:
                actions = await self._on_frame(frame_bgr, frame_id)
            except Exception:
                log.exception("Frame handler raised an exception (frame %d)", frame_id)
                queue.task_done()
                continue

            for action_dict in actions:
                try:
                    # Patch frame_id into the action if not already set
                    action_dict.setdefault("frame_id", frame_id)
                    cmd   = ActionCommand(**{k: action_dict.get(k, v)
                                            for k, v in ActionCommand().__dict__.items()})
                    await self._send_text(ws, encode_command(cmd))
                    self.metrics.actions_sent += 1
                except websockets.exceptions.ConnectionClosed:
                    # Agent disconnected mid-batch — exit cleanly so the
                    # handler's finally block can cancel this task properly.
                    queue.task_done()
                    return
                except Exception:
                    log.exception("Failed to send action: %r", action_dict)

            queue.task_done()

    async def send_message(self, payload: dict[str, Any] | str) -> bool:
        """
        Send a text JSON command to the currently connected agent.
        Returns False if no agent is connected (or send fails).
        """
        ws = self._active_ws
        if ws is None:
            return False
        try:
            text = payload if isinstance(payload, str) else json.dumps(payload)
            await self._send_text(ws, text)
            return True
        except Exception:
            log.exception("Failed to send message to agent")
            return False

    async def _handle_text_frame(self, raw_msg: str) -> None:
        try:
            msg = decode_command(raw_msg)
        except Exception:
            log.debug("Ignoring invalid text frame from agent")
            return

        if self._on_text is None:
            return

        try:
            result = self._on_text(msg)
            if asyncio.iscoroutine(result):
                await result
        except Exception:
            t = msg.get("type")
            if t == MsgType.USER_INPUT:
                log.exception("Agent text handler failed for user_input message")
            else:
                log.exception("Agent text handler failed")

    async def _send_text(self, ws: ServerConnection, payload: str) -> None:
        async with self._send_lock:
            await ws.send(payload)

    async def _send_status(self, ws: ServerConnection, state: str, msg: str) -> None:
        try:
            await self._send_text(ws, encode_command(StatusMessage(state=state, message=msg)))
        except Exception:
            pass


# ── Lazy imports ───────────────────────────────────────────────────────────────

# cv2 is only available inside Docker
try:
    import cv2
except ImportError:
    cv2 = None  # type: ignore[assignment]

# libjpeg-turbo is 2-4× faster than cv2.imdecode for plain JPEG decoding.
# Install with: pip install PyTurboJPEG
try:
    from turbojpeg import TurboJPEG as _TurboJPEG, TJPF_BGR as _TJPF_BGR  # type: ignore
    _turbo: "_TurboJPEG | None" = _TurboJPEG()
    log.debug("JPEG decoder: libjpeg-turbo (TurboJPEG)")
except Exception:
    _turbo = None
    log.debug("JPEG decoder: cv2.imdecode (TurboJPEG not available)")


# ── Helpers ────────────────────────────────────────────────────────────────────

def _jpeg_to_bgr(data: bytes) -> np.ndarray:
    """Decode JPEG bytes → OpenCV BGR ndarray.

    Prefers libjpeg-turbo (PyTurboJPEG) for speed; falls back to cv2.imdecode.
    """
    if _turbo is not None:
        img = _turbo.decode(data, pixel_format=_TJPF_BGR)
        if img is None:
            raise ValueError("TurboJPEG returned None — invalid JPEG?")
        return img
    arr = np.frombuffer(data, dtype=np.uint8)
    img = cv2.imdecode(arr, cv2.IMREAD_COLOR)
    if img is None:
        raise ValueError("cv2.imdecode returned None — invalid JPEG?")
    return img
