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
"""

from __future__ import annotations

import logging
import time
from dataclasses import dataclass
from typing import Any

from src.services.action_planner import ActionPlanner
from src.services.detector import TemplateMatch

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

    @property
    def status(self) -> FlowRuntimeStatus:
        return FlowRuntimeStatus(**self._status.__dict__)

    @property
    def running(self) -> bool:
        return self._status.running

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

    def stop(self) -> None:
        self._status.running = False
        self._status.waiting_until = None
        self._status.waiting_for_match = None
        self._cooldown_until = 0.0
        self._wait_match_start = None

    def tick(
        self,
        matches: list[TemplateMatch],
        planner: ActionPlanner,
        frame_id: int,
    ) -> list[dict]:
        """
        Resolve at most one flow step for the current frame.
        Returns a list with zero or one action command dict.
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
