"""
service/src/main.py
--------------------
Entry point.  Wires all components together:

  WsServer (8765) ─── on_frame() ─── Detector ─── StateMachine ─── Planner
                                          └────────── Recorder
                                          └────────── SharedState
  FastAPI UI (8080) ─── reads SharedState, controls via HTTP

States are loaded from /app/states.json (hot-reloadable via the dashboard).
Edit that file and click "Reload States" — no container restart needed.
"""

from __future__ import annotations

import asyncio
import functools
import logging
import sys
import time
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

import cv2
import numpy as np

sys.path.insert(0, "/app")

from config.settings import settings
from config.states_loader import load_states
from shared.protocol import MsgType, TeachModeCommand, encode_command
from src.core.circuit_breaker import CircuitBreaker
from src.core.pipeline_runner import PipelineRunner
from src.core.shared_state import SharedState
from src.core.state_machine import StateMachine
from src.recording.flow_author import FlowAuthor
from src.recording.recorder import Recorder
from src.services.action_planner import ActionPlanner
from src.services.detector import TemplateDetector
from src.transport.ws_server import WsServer
from src.ui.server import annotate_frame, create_app
from src.ui.server import serve as serve_ui

# ── Logging ────────────────────────────────────────────────────────────────────

def _configure_logging() -> None:
    fmt = (
        '{"time":"%(asctime)s","level":"%(levelname)s","name":"%(name)s","msg":"%(message)s"}'
        if settings.log_json
        else "%(asctime)s [%(levelname)s] %(name)s: %(message)s"
    )
    logging.basicConfig(level=settings.log_level.upper(), format=fmt, stream=sys.stdout)

log = logging.getLogger("mhwilds.service")

# Single-threaded executor so OCR (blocking ONNX inference) never blocks the
# asyncio event loop.  max_workers=1 preserves the sequential single-task
# guarantee required by OcrReader.
_OCR_EXECUTOR = ThreadPoolExecutor(max_workers=1, thread_name_prefix="ocr")

# ── States path ────────────────────────────────────────────────────────────────

STATES_PATH = Path("/app/states.json")

# ── State machine holder (mutable reference for hot-reload) ───────────────────

class _SMHolder:
    """Wraps StateMachine so on_frame always sees the current instance."""
    def __init__(self, sm: StateMachine) -> None:
        self.sm = sm

# ── Main ───────────────────────────────────────────────────────────────────────

async def main() -> None:
    _configure_logging()
    log.info(
        "Starting MHWilds service  ws=%s:%d  ui=0.0.0.0:8080",
        settings.ws_host, settings.ws_port,
    )

    # ── Load states from JSON ──────────────────────────────────────────────────
    states_dict, initial_state = load_states(STATES_PATH)
    STATE_NAMES: list[str] = list(states_dict.keys())   # mutable — updated on reload

    # ── Component creation ─────────────────────────────────────────────────────
    shared   = SharedState()
    recorder = Recorder(Path("recordings"))
    flow_author = FlowAuthor(Path("recordings/flows"), settings.template_dir)
    shared.teach_crop_config = flow_author.get_crop_config()
    pipeline_runner = PipelineRunner()
    pipeline_runner.configure(flow_author.load_flow)
    holder   = _SMHolder(
        StateMachine(states=states_dict, initial_state=initial_state, error_state="error")
    )
    detector = TemplateDetector(
        template_dir     = settings.template_dir,
        global_threshold = settings.detection_threshold,
    )
    planner  = ActionPlanner()
    breaker  = CircuitBreaker(
        threshold = settings.circuit_breaker_threshold,
        cooldown  = settings.circuit_breaker_cooldown,
    )

    # ── States hot-reload callback ─────────────────────────────────────────────

    def reload_states() -> None:
        new_states, new_initial = load_states(STATES_PATH)
        holder.sm = StateMachine(
            states        = new_states,
            initial_state = new_initial,
            error_state   = "error",
        )
        STATE_NAMES.clear()
        STATE_NAMES.extend(new_states.keys())
        log.info("States reloaded: %d states, initial=%s", len(new_states), new_initial)

    def _sync_pipeline_status() -> None:
        ps = pipeline_runner.status
        # Keep flow_* fields populated for backward-compat (UI badges, overlay, etc.)
        shared.flow_running = ps.running
        shared.flow_name = ps.flow_name or None
        shared.flow_step_index = ps.flow_step_index
        shared.flow_step_count = ps.flow_step_count
        shared.flow_waiting_for = ps.flow_waiting_for
        # Pipeline-specific fields
        shared.pipeline_running = ps.running
        shared.pipeline_loop = ps.loop
        shared.pipeline_step_index = ps.step_index
        shared.pipeline_step_count = ps.step_count
        shared.pipeline_steps = [
            {
                "flow_name": s.flow_name,
                "repeat": s.repeat,
                "done_count": s.done_count,
                "active": s.active,
                "done": s.done,
            }
            for s in ps.steps
        ]
        shared.session_ocr = pipeline_runner.session_ocr

    def _get_teach_crop_config() -> dict:
        cfg = flow_author.get_crop_config()
        shared.teach_crop_config = cfg
        return cfg

    def _set_teach_crop_config(
        *,
        strategy: str | None = None,
        width_ratio: float | None = None,
        height_ratio: float | None = None,
        anchor_x: float | None = None,
        anchor_y: float | None = None,
        click_target: str | None = None,
    ) -> dict:
        cfg = flow_author.update_crop_config(
            strategy=strategy,
            width_ratio=width_ratio,
            height_ratio=height_ratio,
            anchor_x=anchor_x,
            anchor_y=anchor_y,
            click_target=click_target,
        )
        shared.teach_crop_config = cfg
        return cfg

    # ── Frame handler ──────────────────────────────────────────────────────────

    async def on_frame(frame_bgr: np.ndarray, frame_id: int) -> list[dict]:
        sm = holder.sm   # always dereference — supports hot-reload
        flow_author.update_latest_frame(frame_bgr)
        _sync_pipeline_status()

        # ① Paused — skip processing but still stream the annotated frame
        if shared.paused:
            overlay_state = shared.current_state
            if shared.flow_running and shared.flow_name:
                overlay_state = (
                    f"flow:{shared.flow_name} "
                    f"[{shared.flow_step_index}/{shared.flow_step_count}]"
                )
            shared.annotated_frame = _encode_jpeg(
                annotate_frame(
                    frame_bgr,
                    shared.detections,
                    overlay_state,
                    teach_inputs=list(shared.recent_teach_inputs),
                    teaching=shared.teaching,
                )
            )
            return []

        # ② Circuit breaker guard
        if not breaker.allow():
            log.warning("Circuit OPEN — skipping frame %d", frame_id)
            return []

        try:
            # ③ Detect templates
            # Flow replay only detects the template needed by the current step.
            if pipeline_runner.running:
                bool_det = {}
                loc_det = []
                step = pipeline_runner.current_step
                if isinstance(step, dict):
                    action_name = str(step.get("action", ""))
                    match_name  = str(step.get("match", "")).strip()

                    if action_name == "click_match" and match_name:
                        click_target = str(step.get("click_target", "match_center")).strip().lower()
                        if click_target != "recorded_click_json":
                            hint_x = step.get("x")
                            hint_y = step.get("y")
                            off_x  = step.get("offset_x")
                            off_y  = step.get("offset_y")
                            m = detector.detect_one(
                                frame_bgr,
                                match_name,
                                hint_x=float(hint_x) if hint_x is not None else None,
                                hint_y=float(hint_y) if hint_y is not None else None,
                                offset_x=float(off_x) if off_x is not None else None,
                                offset_y=float(off_y) if off_y is not None else None,
                            )
                            if m is not None:
                                loc_det = [m]

                    elif action_name == "wait_for_match" and match_name:
                        # Only presence matters — no location/click hints needed.
                        m = detector.detect_one(frame_bgr, match_name)
                        if m is not None:
                            loc_det = [m]

                    elif action_name in ("log_ocr", "break_if_ocr"):
                        # Detect the anchor template if the step uses one.
                        anchor = str(step.get("anchor", "")).strip()
                        if anchor:
                            m = detector.detect_one(frame_bgr, anchor)
                            if m is not None:
                                loc_det = [m]
            else:
                bool_det = detector.detect_all(frame_bgr)
                loc_det = detector.detect_with_locations(frame_bgr)

            log.debug(
                "frame=%d state=%s flow=%s found=%s",
                frame_id,
                sm.state,
                shared.flow_name if shared.flow_running else "-",
                [d.name for d in loc_det],
            )

            # ④ Update UI shared state — annotated frame for MJPEG stream
            shared.detections = loc_det
            overlay_state = sm.state
            if shared.flow_running and shared.flow_name:
                overlay_state = (
                    f"flow:{shared.flow_name} "
                    f"[{shared.flow_step_index}/{shared.flow_step_count}]"
                )
            shared.annotated_frame = annotate_frame(
                frame_bgr,
                loc_det,
                overlay_state,
                teach_inputs=list(shared.recent_teach_inputs),
                teaching=shared.teaching,
            )

            actions: list[dict]
            record_state = sm.state

            # ⑤ Pipeline replay mode takes priority over FSM.
            if pipeline_runner.running:
                _cur = pipeline_runner.current_step
                _action = str(_cur.get("action", "")) if isinstance(_cur, dict) else ""
                if _action in ("log_ocr", "break_if_ocr"):
                    # OCR (ONNX inference) is CPU-blocking — run in dedicated thread
                    # to keep the asyncio event loop free for incoming frames and UI.
                    _tick_fn = functools.partial(
                        pipeline_runner.tick, loc_det, planner, frame_id,
                        frame_bgr=frame_bgr,
                    )
                    actions = await asyncio.get_running_loop().run_in_executor(
                        _OCR_EXECUTOR, _tick_fn
                    )
                else:
                    actions = pipeline_runner.tick(loc_det, planner, frame_id, frame_bgr=frame_bgr)
                _sync_pipeline_status()

                if shared.flow_name:
                    shared.current_state = f"flow:{shared.flow_name}"
                    record_state = shared.current_state
            else:
                # ⑥ Handle forced state transition from UI (FSM mode only)
                if shared.requested_state:
                    target = shared.requested_state
                    shared.requested_state = None
                    try:
                        sm.force_state(target, reason="ui_request")
                        log.info("Forced state → %s", target)
                    except ValueError as exc:
                        log.warning("Force state failed: %s", exc)

                # ⑦ Drive the FSM
                prev_state = sm.state
                sm.update(bool_det)

                # ⑧ Track state changes
                if sm.state != prev_state:
                    reason = sm.history[-1].reason if sm.history else "transition"
                    shared.state_history.append(
                        {
                            "state": prev_state,
                            "to": sm.state,
                            "reason": reason,
                            "t": round(time.time(), 2),
                        }
                    )
                    if recorder.is_recording:
                        recorder.record_state_change(prev_state, sm.state, reason)

                shared.current_state = sm.state
                record_state = sm.state

                # ⑨ Resolve FSM actions
                raw_actions = sm.pending_actions()
                actions = planner.resolve(raw_actions, loc_det, sm.state, frame_id)

            # ⑩ Record
            if recorder.is_recording:
                _, raw_jpeg_buf = cv2.imencode(
                    ".jpg", frame_bgr, [cv2.IMWRITE_JPEG_QUALITY, 85]
                )
                recorder.record_frame(frame_id, record_state, loc_det, raw_jpeg_buf.tobytes())
                for a in actions:
                    recorder.record_action(frame_id, a)

            # ⑪ Update action history for UI
            for a in actions:
                shared.recent_actions.append(a)

            breaker.success()
            return actions

        except Exception:
            breaker.failure()
            log.exception("Error processing frame %d", frame_id)
            return []

    # ── Metrics sync coroutine ─────────────────────────────────────────────────

    async def _sync_metrics(ws_srv: WsServer) -> None:
        while True:
            await asyncio.sleep(1)
            m = ws_srv.metrics
            shared.fps             = m.last_fps
            shared.frames_received = m.frames_received
            shared.actions_sent    = m.actions_sent
            shared.errors          = m.decode_errors
            log.info("metrics  %s  sm=%r", m, holder.sm)

    async def _on_agent_text(msg: dict) -> None:
        if msg.get("type") != MsgType.USER_INPUT:
            return

        if shared.teaching:
            shared.recent_teach_inputs.append({
                "action": msg.get("action", ""),
                "x": msg.get("x"),
                "y": msg.get("y"),
                "button": msg.get("button", "left"),
                "key": msg.get("key", ""),
                "dx": msg.get("dx", 0),
                "duration": msg.get("duration", 0.0),
                "t": round(float(msg.get("timestamp", time.monotonic())), 3),
            })

        added = flow_author.record_user_input(msg)
        if not added:
            return

        shared.teach_action_count = flow_author.action_count
        for action in added:
            shared.recent_teach_actions.append(action)
            if action.get("action") == "click_match" and action.get("match"):
                shared.teach_generated_templates.append(action["match"])

    async def _teach_start(flow_name: str) -> dict:
        flow_name = flow_name.strip()
        if not flow_name:
            raise ValueError("flow_name is required")

        pipeline_runner.stop()
        _sync_pipeline_status()
        flow_author.start(flow_name)
        shared.teaching = True
        shared.teach_state = flow_name
        shared.teach_action_count = 0
        shared.recent_teach_actions.clear()
        shared.recent_teach_inputs.clear()
        shared.teach_generated_templates.clear()
        shared.paused = True  # avoid FSM transitions while the user is demonstrating

        sent = await ws_server.send_message(
            encode_command(TeachModeCommand(enabled=True, state=flow_name))
        )
        return {"ok": True, "agent_connected": sent, "flow_name": flow_name}

    async def _teach_stop() -> dict:
        target_state = shared.teach_state or ""
        sent = await ws_server.send_message(
            encode_command(TeachModeCommand(enabled=False, state=target_state))
        )

        result = flow_author.stop()
        if result.get("saved"):
            detector.reload_templates()

        shared.teaching = False
        shared.teach_state = None
        shared.teach_action_count = 0
        shared.teach_generated_templates.clear()
        for name in flow_author.generated_templates[-12:]:
            shared.teach_generated_templates.append(name)

        return {"ok": True, "agent_connected": sent, **result}

    async def _pipeline_run_start(steps: list[dict], loop: bool = False) -> dict:
        """Start a multi-step pipeline."""
        if not steps:
            raise ValueError("Pipeline must have at least one step")
        if shared.teaching:
            raise ValueError("Stop flow recording before running a pipeline")

        pipeline_runner.start(steps, loop=loop)
        shared.flow_loop = loop
        shared.recent_actions.clear()
        shared.paused = False
        _sync_pipeline_status()
        if shared.flow_name:
            shared.current_state = f"flow:{shared.flow_name}"
        return {
            "ok": True,
            "pipeline_step_count": shared.pipeline_step_count,
            "loop": loop,
            "paused": shared.paused,
        }

    async def _flow_run_start(flow_name: str, loop: bool = False) -> dict:
        """Backward-compat: run a single flow as a one-step pipeline."""
        flow_name = flow_name.strip()
        if not flow_name:
            raise ValueError("flow_name is required")
        result = await _pipeline_run_start(
            [{"flow_name": flow_name, "repeat": 1}], loop=loop
        )
        result["flow_name"] = flow_name
        return result

    async def _flow_run_stop() -> dict:
        pipeline_runner.stop()
        shared.flow_loop = False
        _sync_pipeline_status()
        shared.current_state = holder.sm.state
        return {
            "ok": True,
            "flow_running": shared.flow_running,
            "flow_name": shared.flow_name,
            "step_index": shared.flow_step_index,
            "step_count": shared.flow_step_count,
        }

    # ── Build servers ──────────────────────────────────────────────────────────

    ws_server = WsServer(
        host     = settings.ws_host,
        port     = settings.ws_port,
        on_frame = on_frame,
        on_text  = _on_agent_text,
    )

    ui_app = create_app(
        shared              = shared,
        recorder            = recorder,
        states              = STATE_NAMES,
        reload_templates    = detector.reload_templates,
        reload_states       = reload_states,
        states_path         = STATES_PATH,
        template_dir        = settings.template_dir,
        teach_start         = _teach_start,
        teach_stop          = _teach_stop,
        flow_run_start      = _flow_run_start,
        flow_run_stop       = _flow_run_stop,
        pipeline_run_start  = _pipeline_run_start,
        list_flows          = flow_author.list_flows,
        get_flow            = flow_author.load_flow,
        save_flow           = flow_author.save_flow,
        delete_flow         = flow_author.delete_flow,
        list_templates      = detector.list_templates,
        get_thresholds      = detector.get_thresholds,
        set_threshold       = detector.set_threshold,
        get_teach_crop_config = _get_teach_crop_config,
        set_teach_crop_config = _set_teach_crop_config,
    )

    # ── Run everything concurrently ────────────────────────────────────────────

    log.info("Dashboard → http://localhost:8080")
    await asyncio.gather(
        ws_server.serve(),
        serve_ui(ui_app, host="0.0.0.0", port=8080),
        _sync_metrics(ws_server),
    )


# ── Helpers ────────────────────────────────────────────────────────────────────

def _encode_jpeg(frame: np.ndarray | bytes) -> bytes:
    if isinstance(frame, bytes):
        return frame
    _, buf = cv2.imencode(".jpg", frame, [cv2.IMWRITE_JPEG_QUALITY, 70])
    return buf.tobytes()


if __name__ == "__main__":
    asyncio.run(main())
