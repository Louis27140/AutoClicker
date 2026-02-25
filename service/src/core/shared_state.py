"""
service/src/core/shared_state.py
---------------------------------
Mutable state shared between:
  • The WebSocket processing loop  (writes frame data, state, detections)
  • The FastAPI UI server           (reads for dashboard, writes control commands)

Both run in the same asyncio event loop → no locking needed for simple reads/writes.
Use asyncio.Lock only if you add multi-step atomic operations.
"""

from __future__ import annotations

from collections import deque
from dataclasses import dataclass, field
from typing import TYPE_CHECKING

if TYPE_CHECKING:
    from src.services.detector import TemplateMatch


@dataclass
class SharedState:
    # ── Automation ────────────────────────────────────────────────────────────
    current_state: str = "unknown"
    paused: bool = False

    # Set by the UI to request a forced state transition; cleared by main loop.
    requested_state: str | None = None

    # ── Recording ─────────────────────────────────────────────────────────────
    recording: bool = False
    recording_session_id: str | None = None
    teaching: bool = False
    teach_state: str | None = None
    teach_action_count: int = 0
    flow_running: bool = False
    flow_loop: bool = False          # restart flow automatically when it completes
    flow_name: str | None = None
    flow_step_index: int = 0
    flow_step_count: int = 0
    flow_waiting_for: str | None = None

    # ── Pipeline ──────────────────────────────────────────────────────────────
    pipeline_running: bool = False
    pipeline_loop: bool = False
    pipeline_step_index: int = 0
    pipeline_step_count: int = 0
    pipeline_steps: list = field(default_factory=list)  # list of PipelineStepStatus dicts
    # OCR stats from log_ocr actions: {label: {last, total, count}}
    session_ocr: dict = field(default_factory=dict)

    # ── Live frame (JPEG with detection overlay) ──────────────────────────────
    annotated_frame: bytes | None = None

    # Last set of detected template matches
    detections: list = field(default_factory=list)  # list[TemplateMatch]

    # ── History (bounded deques for the dashboard) ────────────────────────────
    recent_actions: deque = field(
        default_factory=lambda: deque(maxlen=30)
    )
    recent_teach_actions: deque = field(
        default_factory=lambda: deque(maxlen=30)
    )
    recent_teach_inputs: deque = field(
        default_factory=lambda: deque(maxlen=30)
    )
    teach_generated_templates: deque = field(
        default_factory=lambda: deque(maxlen=12)
    )
    teach_crop_config: dict = field(default_factory=dict)
    state_history: deque = field(
        default_factory=lambda: deque(maxlen=15)
    )

    # ── Metrics (synced from WsServer.metrics each tick) ─────────────────────
    fps: float = 0.0
    frames_received: int = 0
    actions_sent: int = 0
    errors: int = 0
