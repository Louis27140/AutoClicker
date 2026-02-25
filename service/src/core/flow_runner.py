"""
service/src/core/flow_runner.py
--------------------------------
Runtime for a linear visual flow (authoring-by-doing replay).

The runner emits at most one action per frame. `wait` steps are handled locally
to avoid queueing future actions while the agent is sleeping.

Supported action types
----------------------
  wait            – sleep for N seconds
  wait_for_match  – block until a template is visible (or timeout elapses)
  click_match     – wait for a template then click it
  click / keypress / scroll – static steps resolved immediately
  break_if_match  – end flow early if a template is/isn't detected in a region
  break_if_ocr    – end flow early based on a numeric OCR comparison
  log_ocr         – read a number from screen and emit it to the stats collector
"""

from __future__ import annotations

import logging
import time
from dataclasses import dataclass
from typing import Any, Callable

import numpy as np

from src.services.action_planner import ActionPlanner
from src.services.detector import TemplateMatch
from src.services.ocr_reader import OcrReader

_ocr = OcrReader()   # shared lazy-init instance

log = logging.getLogger(__name__)


@dataclass
class FlowRuntimeStatus:
    running: bool = False
    flow_name: str = ""
    step_index: int = 0
    step_count: int = 0
    done: bool = False
    waiting_until: float | None = None
    waiting_for_match: str | None = None
    last_error: str | None = None


class FlowRunner:
    def __init__(self) -> None:
        self._status = FlowRuntimeStatus()
        self._steps: list[dict[str, Any]] = []
        self._cooldown_until = 0.0
        self._wait_match_start: float | None = None   # for wait_for_match timeout
        self._loop_break_requested: bool = False

    @property
    def status(self) -> FlowRuntimeStatus:
        return FlowRuntimeStatus(**self._status.__dict__)

    @property
    def running(self) -> bool:
        return self._status.running

    @property
    def loop_break_requested(self) -> bool:
        return self._loop_break_requested

    @property
    def current_step(self) -> dict[str, Any] | None:
        if not self._status.running:
            return None
        if self._status.step_index < 0 or self._status.step_index >= len(self._steps):
            return None
        step = self._steps[self._status.step_index]
        return step if isinstance(step, dict) else None

    def start(self, flow_name: str, steps: list[dict[str, Any]]) -> None:
        self._steps = [s for s in steps if isinstance(s, dict)]
        self._status = FlowRuntimeStatus(
            running=True,
            flow_name=flow_name,
            step_index=0,
            step_count=len(self._steps),
            done=False,
            waiting_until=None,
            waiting_for_match=None,
            last_error=None,
        )
        self._cooldown_until = 0.0
        self._wait_match_start = None
        self._loop_break_requested = False

    def stop(self) -> None:
        self._status.running = False
        self._status.waiting_until = None
        self._status.waiting_for_match = None
        self._cooldown_until = 0.0
        self._wait_match_start = None
        self._loop_break_requested = False

    def tick(
        self,
        matches: list[TemplateMatch],
        planner: ActionPlanner,
        frame_id: int,
        *,
        frame_bgr: np.ndarray | None = None,
        on_ocr: Callable[[str, float], None] | None = None,
    ) -> list[dict]:
        """
        Resolve at most one flow step for the current frame.
        Returns a list with zero or one action command dict.

        frame_bgr : raw frame pixels needed by OCR actions (break_if_ocr / log_ocr).
        on_ocr    : callback(label, value) invoked when a log_ocr step fires.
        """
        if not self._status.running:
            return []

        self._status.waiting_for_match = None
        now = time.monotonic()

        if self._status.waiting_until is not None:
            if now < self._status.waiting_until:
                return []
            self._status.waiting_until = None

        if now < self._cooldown_until:
            return []

        if self._status.step_index >= len(self._steps):
            self._status.running = False
            self._status.done = True
            return []

        step = self._steps[self._status.step_index]
        action_name = str(step.get("action", "noop"))

        # ── wait ─────────────────────────────────────────────────────────────
        if action_name == "wait":
            duration = max(0.0, float(step.get("duration", 0.0)))
            self._status.step_index += 1
            self._status.waiting_until = now + duration
            self._cooldown_until = now
            return []

        # ── wait_for_match ───────────────────────────────────────────────────
        # Blocks until the named template is visible in the current detections.
        # Optional `timeout` (seconds, default 120): if no match found within
        # that duration the step is skipped with a warning so the flow continues.
        if action_name == "wait_for_match":
            match_name = str(step.get("match", "")).strip()
            timeout    = float(step.get("timeout", 120.0))

            if not match_name:
                # No template specified — skip immediately
                self._status.step_index += 1
                self._wait_match_start = None
                return []

            # Arm the timer on the first frame we see this step
            if self._wait_match_start is None:
                self._wait_match_start = now
                log.info("wait_for_match: waiting for '%s' (timeout=%.0fs)", match_name, timeout)

            elapsed = now - self._wait_match_start

            # Check timeout
            if timeout > 0 and elapsed > timeout:
                log.warning(
                    "wait_for_match: timeout after %.1fs waiting for '%s' — skipping",
                    elapsed, match_name,
                )
                self._status.step_index += 1
                self._wait_match_start = None
                self._status.waiting_for_match = None
                return []

            # Check if the template is currently visible
            found = any(m.name == match_name for m in matches)
            if found:
                log.info("wait_for_match: found '%s' after %.1fs", match_name, elapsed)
                self._status.step_index += 1
                self._wait_match_start = None
                self._status.waiting_for_match = None
                return []

            # Still waiting
            self._status.waiting_for_match = match_name
            return []

        # ── break_if_match ───────────────────────────────────────────────────
        # Checks whether a named template is visible (optionally restricted to a
        # normalised screen region).  If the condition is met the flow ends early
        # and the pipeline runner is asked to stop repeating this step.
        #
        # Fields:
        #   match      – template name (required)
        #   region_x/y/w/h – normalised [0–1] rectangle; defaults to full frame
        #   invert     – when True: break when template is NOT found (default False)
        if action_name == "break_if_match":
            match_name = str(step.get("match", "")).strip()
            rx  = float(step.get("region_x", 0.0))
            ry  = float(step.get("region_y", 0.0))
            rw  = float(step.get("region_w", 1.0))
            rh  = float(step.get("region_h", 1.0))
            invert = bool(step.get("invert", False))

            found = False
            if match_name:
                for m in matches:
                    if m.name == match_name:
                        # Accept if center falls within the specified region
                        if rx <= m.center_x <= rx + rw and ry <= m.center_y <= ry + rh:
                            found = True
                            break

            condition_met = (not found) if invert else found

            if condition_met:
                log.info(
                    "break_if_match: '%s' condition met (found=%s invert=%s) — breaking loop",
                    match_name, found, invert,
                )
                self._loop_break_requested = True
                self._status.running = False
                self._status.done = True
                return []

            # Condition not met — advance past this step and continue the flow
            self._status.step_index += 1
            return []

        # ── break_if_ocr ─────────────────────────────────────────────────────
        # Reads a number from a screen region via OCR and compares it against
        # a threshold.  If the condition is met the flow ends early and the
        # pipeline runner stops repeating.
        #
        # Fields:
        #   region_x/y/w/h – normalised region to read (required)
        #   operator        – ">=" | "<=" | ">" | "<" | "==" | "!=" (default ">=")
        #   value           – numeric threshold to compare against (required)
        if action_name == "break_if_ocr":
            if frame_bgr is None:
                log.warning("break_if_ocr: no frame_bgr available — skipping step")
                self._status.step_index += 1
                return []

            region = _resolve_ocr_region(step, matches)
            if region is None:
                # Anchor not detected this frame — skip, will retry next frame
                return []

            rx, ry, rw, rh = region
            op = str(step.get("operator", ">=")).strip()
            threshold = float(step.get("value", 0.0))

            read_val = _ocr.read_number(frame_bgr, rx, ry, rw, rh)
            log.debug("break_if_ocr: read=%.3g threshold=%.3g op=%s", read_val or 0, threshold, op)

            condition_met = False
            if read_val is not None:
                condition_met = _compare(read_val, op, threshold)

            if condition_met:
                log.info(
                    "break_if_ocr: condition met (%.3g %s %.3g) — breaking loop",
                    read_val, op, threshold,
                )
                self._loop_break_requested = True
                self._status.running = False
                self._status.done = True
                return []

            self._status.step_index += 1
            return []

        # ── log_ocr ──────────────────────────────────────────────────────────
        # Reads a number from a screen region and emits it via on_ocr callback.
        # Does NOT affect loop control — use it to track farm stats.
        #
        # Fields:
        #   region_x/y/w/h – normalised region to read (required)
        #   label           – stat name, e.g. "ironite" (default "ocr")
        if action_name == "log_ocr":
            if frame_bgr is None:
                log.warning("log_ocr: no frame_bgr available — skipping step")
                self._status.step_index += 1
                return []

            region = _resolve_ocr_region(step, matches)
            if region is None:
                # Anchor not detected this frame — skip, will retry next frame
                return []

            rx, ry, rw, rh = region
            label = str(step.get("label", "ocr")).strip() or "ocr"

            read_val = _ocr.read_number(frame_bgr, rx, ry, rw, rh)
            if read_val is not None:
                log.info("log_ocr '%s': %.3g", label, read_val)
                if on_ocr is not None:
                    on_ocr(label, read_val)

            self._status.step_index += 1
            return []

        # ── click_match ──────────────────────────────────────────────────────
        resolved = planner.resolve(
            state_actions=[step],
            matches=matches,
            current_state=f"flow:{self._status.flow_name}",
            frame_id=frame_id,
        )

        if action_name == "click_match":
            if not resolved:
                match_name = str(step.get("match", "")).strip()
                self._status.waiting_for_match = match_name or None
                return []
            self._status.step_index += 1
            self._cooldown_until = now + 0.05
            return resolved[:1]

        # ── static steps (click / keypress / scroll / …) ─────────────────────
        self._status.step_index += 1
        self._cooldown_until = now + 0.05
        return resolved[:1]


def _resolve_ocr_region(
    step: dict,
    matches: list,
) -> tuple[float, float, float, float] | None:
    """
    Resolve the OCR bounding box for a break_if_ocr / log_ocr step.

    Two modes
    ---------
    Anchor mode  (anchor field is non-empty):
        Finds the named template in *matches* and places the OCR rectangle
        relative to the template's detected centre:
            rx = anchor.center_x + anchor_dx
            ry = anchor.center_y + anchor_dy

    Absolute mode (anchor field is empty or absent):
        Uses region_x / region_y / region_w / region_h directly.

    Returns (rx, ry, rw, rh) or None if anchor mode is requested but the
    anchor template was not detected in the current frame.
    """
    anchor = str(step.get("anchor", "")).strip()
    rw = float(step.get("region_w", 0.15))
    rh = float(step.get("region_h", 0.04))

    if anchor:
        for m in matches:
            if m.name == anchor:
                dx = float(step.get("anchor_dx", 0.0))
                dy = float(step.get("anchor_dy", 0.0))
                return m.center_x + dx, m.center_y + dy, rw, rh
        log.debug("_resolve_ocr_region: anchor '%s' not found in current matches", anchor)
        return None

    return (
        float(step.get("region_x", 0.0)),
        float(step.get("region_y", 0.0)),
        rw,
        rh,
    )


def _compare(a: float, op: str, b: float) -> bool:
    if op == ">=" : return a >= b
    if op == "<=" : return a <= b
    if op == ">"  : return a >  b
    if op == "<"  : return a <  b
    if op == "==" : return a == b
    if op == "!=" : return a != b
    log.warning("break_if_ocr: unknown operator %r — treating as False", op)
    return False
