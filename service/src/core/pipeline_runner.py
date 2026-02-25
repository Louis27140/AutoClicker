"""
service/src/core/pipeline_runner.py
-------------------------------------
Orchestrates a sequence of flows, each with a configurable repeat count.

A pipeline is an ordered list of (flow_name, repeat) steps:
  [(farm_route, 3), (return_hub, 1)]

On each step completion the repeat counter is incremented; when repeats are
exhausted the runner advances to the next step.  When all steps finish it
either stops (loop=False) or restarts from step 0 (loop=True).

Usage:
    runner = PipelineRunner()
    runner.configure(load_flow=flow_author.load_flow)
    runner.start(
        [{"flow_name": "farm", "repeat": 3}, {"flow_name": "hub", "repeat": 1}],
        loop=True,
    )
    # Each frame:
    actions = runner.tick(matches, planner, frame_id)
"""

from __future__ import annotations

import logging
from dataclasses import dataclass, field
from typing import Any, Callable

import numpy as np

from src.core.flow_runner import FlowRunner
from src.services.action_planner import ActionPlanner
from src.services.detector import TemplateMatch

log = logging.getLogger(__name__)


@dataclass
class PipelineStep:
    flow_name: str
    repeat: int = 1           # total times to run this flow
    gate_match: str = ""      # if set: wait for this template before each run
    gate_timeout: float = 120.0  # seconds before gate times out (0 = infinite)


@dataclass
class PipelineStepStatus:
    flow_name: str
    repeat: int       # total configured repeats
    done_count: int   # repeats completed so far
    active: bool      # currently executing
    done: bool        # all repeats finished


@dataclass
class PipelineStatus:
    running: bool = False
    loop: bool = False
    step_index: int = 0
    step_count: int = 0
    # Inner flow progress (mirrors FlowRuntimeStatus)
    flow_name: str | None = None
    flow_step_index: int = 0
    flow_step_count: int = 0
    flow_waiting_for: str | None = None
    steps: list = field(default_factory=list)   # list[PipelineStepStatus]


class PipelineRunner:
    """Orchestrates a linear sequence of (flow, repeat) steps with optional loop."""

    def __init__(self) -> None:
        self._inner = FlowRunner()
        self._steps: list[PipelineStep] = []
        self._step_index: int = 0
        self._repeat_done: int = 0
        self._running: bool = False
        self._loop: bool = False
        self._load_flow: Callable[[str], dict[str, Any]] | None = None
        # OCR stats accumulated across all flow iterations in this pipeline run.
        # {label: {"last": float, "total": float, "count": int}}
        self._session_ocr: dict[str, dict] = {}

    # ── Configuration ──────────────────────────────────────────────────────────

    def configure(self, load_flow: Callable[[str], dict[str, Any]]) -> None:
        """Inject the flow-loader callback (called once after construction)."""
        self._load_flow = load_flow

    # ── Lifecycle ──────────────────────────────────────────────────────────────

    def start(self, steps: list[dict[str, Any]], loop: bool = False) -> None:
        """Start the pipeline from the first step."""
        if not steps:
            raise ValueError("Pipeline must have at least one step")
        self._steps = [
            PipelineStep(
                flow_name=str(s["flow_name"]).strip(),
                repeat=max(1, int(s.get("repeat", 1))),
                gate_match=str(s.get("gate_match", "")).strip(),
                gate_timeout=float(s.get("gate_timeout", 120.0)),
            )
            for s in steps
        ]
        self._step_index = 0
        self._repeat_done = 0
        self._running = True
        self._loop = loop
        self._session_ocr = {}
        self._start_inner()

    def stop(self) -> None:
        """Stop immediately (inner flow included)."""
        self._inner.stop()
        self._running = False

    # ── Per-frame tick ─────────────────────────────────────────────────────────

    def tick(
        self,
        matches: list[TemplateMatch],
        planner: ActionPlanner,
        frame_id: int,
        *,
        frame_bgr: np.ndarray | None = None,
    ) -> list[dict]:
        """Advance the pipeline by one frame; returns at most one action."""
        if not self._running:
            return []

        actions = self._inner.tick(
            matches, planner, frame_id,
            frame_bgr=frame_bgr,
            on_ocr=self._on_ocr,
        )

        # If the inner flow just finished naturally, advance the pipeline.
        if not self._inner.running:
            self._on_inner_done()

        return actions

    # ── Properties ─────────────────────────────────────────────────────────────

    @property
    def running(self) -> bool:
        return self._running

    @property
    def session_ocr(self) -> dict[str, dict]:
        """OCR stats accumulated since the pipeline was started.

        Returns a shallow copy: {label: {last, total, count}}.
        """
        return dict(self._session_ocr)

    @property
    def current_step(self) -> dict[str, Any] | None:
        """Delegate to inner FlowRunner for targeted-detection hints."""
        return self._inner.current_step

    @property
    def status(self) -> PipelineStatus:
        inner = self._inner.status
        steps_status: list[PipelineStepStatus] = []
        for i, step in enumerate(self._steps):
            if i < self._step_index:
                steps_status.append(PipelineStepStatus(
                    flow_name=step.flow_name,
                    repeat=step.repeat,
                    done_count=step.repeat,
                    active=False,
                    done=True,
                ))
            elif i == self._step_index and self._running:
                steps_status.append(PipelineStepStatus(
                    flow_name=step.flow_name,
                    repeat=step.repeat,
                    done_count=self._repeat_done,
                    active=True,
                    done=False,
                ))
            else:
                steps_status.append(PipelineStepStatus(
                    flow_name=step.flow_name,
                    repeat=step.repeat,
                    done_count=0,
                    active=False,
                    done=False,
                ))

        return PipelineStatus(
            running=self._running,
            loop=self._loop,
            step_index=self._step_index,
            step_count=len(self._steps),
            flow_name=inner.flow_name or None,
            flow_step_index=inner.step_index,
            flow_step_count=inner.step_count,
            flow_waiting_for=inner.waiting_for_match,
            steps=steps_status,
        )

    # ── Internal ───────────────────────────────────────────────────────────────

    def _on_ocr(self, label: str, value: float) -> None:
        """Accumulate a log_ocr reading into the session stats."""
        entry = self._session_ocr.setdefault(label, {"last": 0.0, "total": 0.0, "count": 0})
        entry["last"]  = value
        entry["total"] += value
        entry["count"] += 1
        log.info("Session OCR '%s': last=%.3g total=%.3g count=%d",
                 label, value, entry["total"], entry["count"])

    def _on_inner_done(self) -> None:
        """Called when the inner FlowRunner completes one full run."""
        if not self._running or not self._steps:
            self._running = False
            return

        self._repeat_done += 1
        current = self._steps[self._step_index]

        # A break_if_match action inside the flow requested an early loop exit.
        # Skip all remaining repeats and fall through to advancing the step.
        if self._inner.loop_break_requested:
            log.info(
                "Pipeline step %d/%d '%s': loop break requested — skipping remaining %d repeat(s)",
                self._step_index + 1, len(self._steps),
                current.flow_name, current.repeat - self._repeat_done,
            )
            self._repeat_done = current.repeat   # force exhaustion

        if self._repeat_done < current.repeat:
            log.info(
                "Pipeline step %d/%d '%s': repeat %d/%d",
                self._step_index + 1, len(self._steps),
                current.flow_name, self._repeat_done, current.repeat,
            )
            self._start_inner()
            return

        # Advance to the next step.
        self._step_index += 1
        self._repeat_done = 0

        if self._step_index >= len(self._steps):
            if self._loop:
                log.info("Pipeline complete — looping back to step 0")
                self._step_index = 0
                self._start_inner()
            else:
                log.info("Pipeline complete — stopping")
                self._running = False
            return

        log.info(
            "Pipeline advancing to step %d/%d '%s'",
            self._step_index + 1, len(self._steps),
            self._steps[self._step_index].flow_name,
        )
        self._start_inner()

    def _start_inner(self) -> None:
        """Load the current step's flow and start the inner FlowRunner."""
        if not self._steps or self._step_index >= len(self._steps):
            self._running = False
            return

        if self._load_flow is None:
            raise RuntimeError("PipelineRunner.configure(load_flow=...) was not called")

        step = self._steps[self._step_index]
        try:
            raw = self._load_flow(step.flow_name)
            actions = list(raw.get("actions", []))
            if not isinstance(actions, list):
                raise ValueError(f"Flow '{step.flow_name}' has invalid 'actions'")

            # Prepend a wait_for_match gate if configured for this step.
            # This prevents executing actions before the game is ready (e.g.
            # after a loading screen when the pipeline loops).
            if step.gate_match:
                gate = {
                    "action": "wait_for_match",
                    "match": step.gate_match,
                    "timeout": step.gate_timeout,
                }
                actions = [gate] + actions
                log.info(
                    "Pipeline: gate '%s' (timeout=%.0fs) prepended to flow '%s'",
                    step.gate_match, step.gate_timeout, step.flow_name,
                )

            name = str(raw.get("name") or step.flow_name)
            self._inner.start(name, actions)
            log.info(
                "Pipeline: inner flow '%s' (%d actions) step %d/%d repeat %d/%d",
                name, len(actions),
                self._step_index + 1, len(self._steps),
                self._repeat_done + 1, step.repeat,
            )
        except Exception:
            log.exception("Pipeline: failed to start flow '%s'", step.flow_name)
            self._running = False
            raise
