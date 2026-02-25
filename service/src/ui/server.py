"""
service/src/ui/server.py
--------------------------
FastAPI monitoring and control server.  Runs on port 8080.

Endpoints
---------
  GET  /                              → HTML dashboard
  GET  /stream                        → MJPEG live stream (annotated frames)

  GET  /api/status                    → JSON: state, metrics, detections, history
  GET  /api/states                    → JSON: list of all FSM state names

  POST /api/control/pause             → pause automation
  POST /api/control/resume            → resume automation
  POST /api/control/reload_templates  → hot-reload template images
  POST /api/control/state/{name}      → force FSM transition
  POST /api/control/record/start      → start recording session
  POST /api/control/record/stop       → stop recording session

  GET  /api/recordings                → list all recorded sessions
  GET  /api/recordings/{id}/events    → event log for a session
  GET  /api/recordings/{id}/frames    → list of saved frame IDs
  GET  /api/recordings/{id}/frame/{n} → download a specific frame (JPEG)
    ↑ Use this to extract templates: open in browser → crop → save as PNG
"""

from __future__ import annotations

import asyncio
import io
import logging
from pathlib import Path
from typing import Awaitable, Callable

import cv2
import numpy as np
from fastapi import FastAPI, HTTPException
from fastapi.responses import HTMLResponse, JSONResponse, StreamingResponse
from fastapi.staticfiles import StaticFiles
from pydantic import BaseModel


class FlowSaveBody(BaseModel):
    actions: list[dict]


class ThresholdBody(BaseModel):
    value: float | None = None   # None = reset to default


class PipelineStepBody(BaseModel):
    flow_name: str
    repeat: int = 1
    gate_match: str = ""          # template to wait for before each run (empty = none)
    gate_timeout: float = 120.0   # seconds before gate times out


class PipelineRunBody(BaseModel):
    steps: list[PipelineStepBody]
    loop: bool = False

from src.core.shared_state import SharedState
from src.recording.recorder import Recorder

log = logging.getLogger(__name__)

STATIC_DIR = Path(__file__).parent / "static"

# ── Overlay rendering ──────────────────────────────────────────────────────────

def annotate_frame(
    frame_bgr: np.ndarray,
    detections: list,
    state: str,
    teach_inputs: list[dict] | None = None,
    teaching: bool = False,
) -> bytes:
    """
    Draw detection bounding boxes and state badge on a frame.
    Returns JPEG bytes.
    """
    vis = frame_bgr.copy()
    h, w = vis.shape[:2]

    # State badge (top-left)
    label = f" STATE: {state} "
    (lw, lh), _ = cv2.getTextSize(label, cv2.FONT_HERSHEY_SIMPLEX, 0.6, 1)
    cv2.rectangle(vis, (8, 8), (14 + lw, 18 + lh), (20, 20, 20), -1)
    cv2.putText(vis, label, (10, 14 + lh), cv2.FONT_HERSHEY_SIMPLEX, 0.6,
                (80, 220, 80) if state not in ("error", "unknown") else (80, 80, 220), 2)

    # Detection boxes
    for m in detections:
        x1 = int(m.x * w)
        y1 = int(m.y * h)
        x2 = int((m.x + m.w) * w)
        y2 = int((m.y + m.h) * h)
        cv2.rectangle(vis, (x1, y1), (x2, y2), (0, 220, 80), 2)
        tag = f"{m.name} {m.score:.0%}"
        cv2.putText(vis, tag, (x1, max(y1 - 4, 12)),
                    cv2.FONT_HERSHEY_SIMPLEX, 0.45, (0, 220, 80), 1)

    # Teach-mode click/scroll markers (server-side overlay on the MJPEG stream)
    if teach_inputs:
        marks = [
            e for e in teach_inputs
            if isinstance(e, dict)
            and e.get("action") in ("click", "scroll")
            and e.get("x") is not None
            and e.get("y") is not None
        ][-8:]

        for i, e in enumerate(marks):
            try:
                cx = int(float(e["x"]) * w)
                cy = int(float(e["y"]) * h)
            except Exception:
                continue
            cx = max(0, min(w - 1, cx))
            cy = max(0, min(h - 1, cy))

            age = len(marks) - 1 - i
            is_latest = age == 0
            radius = 10 + min(age, 4) * 2
            color = (40, 200, 255) if not is_latest else (60, 80, 255)  # BGR

            cv2.circle(vis, (cx, cy), radius, color, 2)
            cv2.drawMarker(
                vis, (cx, cy), color,
                markerType=cv2.MARKER_CROSS, markerSize=16, thickness=2
            )

            label = "C" if e.get("action") == "click" else "S"
            if e.get("action") == "click" and e.get("button") and e.get("button") != "left":
                label = str(e.get("button", "left"))[:1].upper()
            cv2.putText(
                vis, label, (cx + 8, max(12, cy - 8)),
                cv2.FONT_HERSHEY_SIMPLEX, 0.45, color, 1
            )

    if teaching:
        badge = " TEACH INPUT CAPTURE "
        (tw, th), _ = cv2.getTextSize(badge, cv2.FONT_HERSHEY_SIMPLEX, 0.5, 1)
        x1 = max(8, w - tw - 20)
        cv2.rectangle(vis, (x1, 8), (x1 + tw + 8, 18 + th), (30, 15, 15), -1)
        cv2.putText(vis, badge, (x1 + 4, 14 + th),
                    cv2.FONT_HERSHEY_SIMPLEX, 0.5, (90, 110, 255), 1)

    _, buf = cv2.imencode(".jpg", vis, [cv2.IMWRITE_JPEG_QUALITY, 70])
    return buf.tobytes()


# ── App factory ────────────────────────────────────────────────────────────────

def create_app(
    shared:           SharedState,
    recorder:         Recorder,
    states:           list[str],
    reload_templates: Callable[[], None] | None = None,
    reload_states:    Callable[[], None] | None = None,
    states_path:      Path | None = None,
    template_dir:     Path | None = None,
    teach_start:      Callable[[str], Awaitable[dict]] | None = None,
    teach_stop:       Callable[[], Awaitable[dict]] | None = None,
    flow_run_start:   Callable[..., Awaitable[dict]] | None = None,
    flow_run_stop:    Callable[[], Awaitable[dict]] | None = None,
    pipeline_run_start: Callable[..., Awaitable[dict]] | None = None,
    list_flows:       Callable[[], list[dict]] | None = None,
    get_flow:         Callable[[str], dict] | None = None,
    save_flow:        Callable[[str, list], None] | None = None,
    delete_flow:      Callable[[str], None] | None = None,
    list_templates:        Callable[[], list[dict]] | None = None,
    get_thresholds:        Callable[[], dict] | None = None,
    set_threshold:         Callable[[str, float | None], None] | None = None,
    get_teach_crop_config: Callable[[], dict] | None = None,
    set_teach_crop_config: Callable[..., dict] | None = None,
) -> FastAPI:
    """
    Build the FastAPI application.

    :param shared:           shared mutable state (written by WS loop, read here)
    :param recorder:         recording manager
    :param states:           list of FSM state names (mutable — updated on reload)
    :param reload_templates: callback to hot-reload detector templates
    :param reload_states:    callback to hot-reload states.json and rebuild FSM
    :param states_path:      path to states.json (for GET /api/states/config)
    :param template_dir:     path to template PNGs (for preview endpoint)
    :param teach_start:      async callback to enable teach mode for a flow name
    :param teach_stop:       async callback to disable teach mode and save flow
    :param flow_run_start:   async callback to run a saved flow
    :param flow_run_stop:    async callback to stop the running flow
    :param list_flows:       callback returning saved flows metadata
    :param get_teach_crop_config: callback returning the current teach crop config
    :param set_teach_crop_config: callback updating the teach crop config
    """
    app = FastAPI(title="MHWilds Monitor", docs_url=None, redoc_url=None)

    if STATIC_DIR.exists():
        app.mount("/static", StaticFiles(directory=str(STATIC_DIR)), name="static")

    # ── Dashboard ──────────────────────────────────────────────────────────────

    @app.get("/", response_class=HTMLResponse)
    async def index():
        path = STATIC_DIR / "index.html"
        if not path.exists():
            return HTMLResponse("<h1>index.html not found</h1>", status_code=404)
        return HTMLResponse(path.read_text(encoding="utf-8"))

    # ── MJPEG stream ───────────────────────────────────────────────────────────

    @app.get("/stream")
    async def stream():
        """
        Multipart MJPEG stream.  Use in an <img src="/stream"> tag.
        Delivers the latest annotated frame at ~20 fps.
        """
        async def generate():
            while True:
                frame = shared.annotated_frame
                if frame:
                    yield (
                        b"--frame\r\n"
                        b"Content-Type: image/jpeg\r\n\r\n" +
                        frame +
                        b"\r\n"
                    )
                await asyncio.sleep(0.05)

        return StreamingResponse(
            generate(),
            media_type="multipart/x-mixed-replace; boundary=frame",
        )

    # ── Status ─────────────────────────────────────────────────────────────────

    @app.get("/api/status")
    async def status():
        return {
            "state":              shared.current_state,
            "paused":             shared.paused,
            "recording":          shared.recording,
            "recording_session":  shared.recording_session_id,
            "teaching":           shared.teaching,
            "teach_state":        shared.teach_state,
            "teach_action_count": shared.teach_action_count,
            "flow_running":         shared.flow_running,
            "flow_loop":            shared.flow_loop,
            "flow_name":            shared.flow_name,
            "flow_step_index":      shared.flow_step_index,
            "flow_step_count":      shared.flow_step_count,
            "flow_waiting_for":     shared.flow_waiting_for,
            "pipeline_running":     shared.pipeline_running,
            "pipeline_loop":        shared.pipeline_loop,
            "pipeline_step_index":  shared.pipeline_step_index,
            "pipeline_step_count":  shared.pipeline_step_count,
            "pipeline_steps":       list(shared.pipeline_steps),
            "session_ocr":          dict(shared.session_ocr),
            "fps":                round(shared.fps, 1),
            "frames_received":    shared.frames_received,
            "actions_sent":       shared.actions_sent,
            "errors":             shared.errors,
            "detections": [
                {
                    "name":  d.name,
                    "score": round(d.score, 3),
                    "cx":    round(d.center_x, 3),
                    "cy":    round(d.center_y, 3),
                }
                for d in shared.detections
            ],
            "recent_actions": list(shared.recent_actions)[-15:],
            "recent_teach_actions": list(shared.recent_teach_actions)[-15:],
            "recent_teach_inputs": list(shared.recent_teach_inputs)[-15:],
            "teach_generated_templates": list(shared.teach_generated_templates),
            "teach_crop_config": dict(shared.teach_crop_config),
            "state_history":  list(shared.state_history)[-10:],
        }

    @app.get("/api/states")
    async def get_states():
        return {"states": states}

    @app.get("/api/flows")
    async def get_flows():
        return {"flows": list_flows() if list_flows else []}

    @app.get("/api/flows/{flow_name}")
    async def get_flow_detail(flow_name: str):
        if get_flow is None:
            raise HTTPException(501, "get_flow not configured")
        try:
            return get_flow(flow_name.strip())
        except FileNotFoundError:
            raise HTTPException(404, f"Flow not found: {flow_name!r}")
        except Exception as exc:
            log.error("Flow load failed: %s", exc)
            raise HTTPException(500, str(exc))

    @app.put("/api/flows/{flow_name}")
    async def save_flow_detail(flow_name: str, body: FlowSaveBody):
        if save_flow is None:
            raise HTTPException(501, "save_flow not configured")
        try:
            save_flow(flow_name.strip(), body.actions)
            log.info("Flow saved via UI: %s (%d actions)", flow_name, len(body.actions))
            return {"ok": True}
        except FileNotFoundError:
            raise HTTPException(404, f"Flow not found: {flow_name!r}")
        except Exception as exc:
            log.error("Flow save failed: %s", exc)
            raise HTTPException(500, str(exc))

    @app.delete("/api/flows/{flow_name}")
    async def del_flow(flow_name: str):
        if delete_flow is None:
            raise HTTPException(501, "delete_flow not configured")
        try:
            delete_flow(flow_name.strip())
            log.info("Flow deleted via UI: %s", flow_name)
            return {"ok": True}
        except FileNotFoundError:
            raise HTTPException(404, f"Flow not found: {flow_name!r}")
        except Exception as exc:
            log.error("Flow delete failed: %s", exc)
            raise HTTPException(500, str(exc))

    @app.get("/api/teach/crop")
    async def get_teach_crop():
        if get_teach_crop_config is None:
            return {"ok": False, "reason": "no crop config callback registered"}
        cfg = get_teach_crop_config()
        shared.teach_crop_config = dict(cfg)
        return {"ok": True, "crop": cfg}

    @app.get("/api/templates")
    async def get_template_list():
        return {"templates": list_templates() if list_templates else []}

    @app.get("/api/templates/thresholds")
    async def get_all_thresholds():
        return {"thresholds": get_thresholds() if get_thresholds else {}}

    @app.put("/api/templates/thresholds/{template_name}")
    async def set_template_threshold(template_name: str, body: ThresholdBody):
        if set_threshold is None:
            raise HTTPException(501, "set_threshold not configured")
        try:
            set_threshold(template_name.strip(), body.value)
            log.info("Threshold set via UI: %s → %s", template_name, body.value)
            return {"ok": True}
        except Exception as exc:
            log.error("Set threshold failed: %s", exc)
            raise HTTPException(500, str(exc))

    @app.get("/api/session/ocr")
    async def get_session_ocr():
        """Return OCR stats accumulated by log_ocr actions in the current pipeline run."""
        return {"session_ocr": dict(shared.session_ocr)}

    @app.delete("/api/session/ocr")
    async def reset_session_ocr():
        """Clear the OCR stats for the current session."""
        shared.session_ocr = {}
        return {"ok": True}

    @app.get("/api/templates/{template_name}.png")
    async def get_template_png(template_name: str):
        if template_dir is None:
            raise HTTPException(404, "template_dir not configured")
        if "/" in template_name or "\\" in template_name or ".." in template_name:
            raise HTTPException(400, "invalid template name")
        path = template_dir / f"{template_name}.png"
        if not path.exists():
            matches = sorted(template_dir.rglob(f"{template_name}.png"))
            if matches:
                path = matches[0]
        if not path.exists():
            raise HTTPException(404, f"Template not found: {template_name}.png")
        return StreamingResponse(io.BytesIO(path.read_bytes()), media_type="image/png")

    # ── Control ────────────────────────────────────────────────────────────────

    @app.post("/api/control/pause")
    async def pause():
        shared.paused = True
        log.info("Automation paused via UI")
        return {"ok": True}

    @app.post("/api/control/resume")
    async def resume():
        shared.paused = False
        log.info("Automation resumed via UI")
        return {"ok": True}

    @app.post("/api/control/teach/start")
    async def teach_begin(flow_name: str = "", state_name: str = ""):
        # `state_name` kept for backward compatibility with the previous UI.
        target = (flow_name or state_name).strip()
        if not target:
            raise HTTPException(400, "Missing flow_name")
        if teach_start is None:
            return {"ok": False, "reason": "no teach_start callback registered"}
        try:
            result = await teach_start(target)
            log.info("Teach flow started via UI: %s", target)
            return result
        except Exception as exc:
            log.error("Teach start failed: %s", exc)
            raise HTTPException(500, str(exc))

    @app.post("/api/control/teach/crop")
    async def teach_crop_set(
        strategy: str | None = None,
        width_ratio: float | None = None,
        height_ratio: float | None = None,
        anchor_x: float | None = None,
        anchor_y: float | None = None,
        click_target: str | None = None,
    ):
        if set_teach_crop_config is None:
            return {"ok": False, "reason": "no crop config callback registered"}
        try:
            cfg = set_teach_crop_config(
                strategy=strategy,
                width_ratio=width_ratio,
                height_ratio=height_ratio,
                anchor_x=anchor_x,
                anchor_y=anchor_y,
                click_target=click_target,
            )
            shared.teach_crop_config = dict(cfg)
            log.info("Teach crop config updated via UI: %s", cfg)
            return {"ok": True, "crop": cfg}
        except Exception as exc:
            log.error("Teach crop config update failed: %s", exc)
            raise HTTPException(400, str(exc))

    @app.post("/api/control/teach/stop")
    async def teach_end():
        if teach_stop is None:
            return {"ok": False, "reason": "no teach_stop callback registered"}
        try:
            result = await teach_stop()
            log.info("Teach mode stopped via UI")
            return result
        except Exception as exc:
            log.error("Teach stop failed: %s", exc)
            raise HTTPException(500, str(exc))

    @app.post("/api/control/flow/run")
    async def flow_run(flow_name: str, loop: bool = False):
        if flow_run_start is None:
            return {"ok": False, "reason": "no flow_run_start callback registered"}
        try:
            result = await flow_run_start(flow_name.strip(), loop)
            log.info("Flow run started via UI: %s (loop=%s)", flow_name, loop)
            return result
        except Exception as exc:
            log.error("Flow run failed: %s", exc)
            raise HTTPException(500, str(exc))

    @app.post("/api/control/flow/stop")
    async def flow_stop():
        if flow_run_stop is None:
            return {"ok": False, "reason": "no flow_run_stop callback registered"}
        try:
            result = await flow_run_stop()
            log.info("Flow run stopped via UI")
            return result
        except Exception as exc:
            log.error("Flow stop failed: %s", exc)
            raise HTTPException(500, str(exc))

    @app.post("/api/control/pipeline/run")
    async def pipeline_run(body: PipelineRunBody):
        if pipeline_run_start is None:
            return {"ok": False, "reason": "no pipeline_run_start callback registered"}
        try:
            steps = [
                {
                    "flow_name":    s.flow_name,
                    "repeat":       s.repeat,
                    "gate_match":   s.gate_match,
                    "gate_timeout": s.gate_timeout,
                }
                for s in body.steps
            ]
            result = await pipeline_run_start(steps, body.loop)
            log.info("Pipeline run started via UI: %d steps (loop=%s)", len(steps), body.loop)
            return result
        except Exception as exc:
            log.error("Pipeline run failed: %s", exc)
            raise HTTPException(500, str(exc))

    @app.post("/api/control/pipeline/stop")
    async def pipeline_stop():
        if flow_run_stop is None:
            return {"ok": False, "reason": "no flow_run_stop callback registered"}
        try:
            result = await flow_run_stop()
            log.info("Pipeline stopped via UI")
            return result
        except Exception as exc:
            log.error("Pipeline stop failed: %s", exc)
            raise HTTPException(500, str(exc))

    @app.post("/api/control/reload_templates")
    async def reload_tpl():
        if reload_templates:
            reload_templates()
            log.info("Templates reloaded via UI")
            return {"ok": True}
        return {"ok": False, "reason": "no reload callback registered"}

    @app.post("/api/control/reload_states")
    async def reload_sts():
        """
        Hot-reload states.json and rebuild the state machine.
        The current automation is reset to the new initial state.
        """
        if reload_states:
            try:
                reload_states()
                log.info("States reloaded via UI")
                return {"ok": True, "states": states}
            except Exception as exc:
                log.error("States reload failed: %s", exc)
                raise HTTPException(500, str(exc))
        return {"ok": False, "reason": "no reload callback registered"}

    @app.get("/api/states/config")
    async def get_states_config():
        """Return the raw content of states.json for display / editing."""
        if states_path and states_path.exists():
            return JSONResponse(content={"json": states_path.read_text(encoding="utf-8")})
        raise HTTPException(404, "states.json not found")

    @app.post("/api/control/state/{state_name}")
    async def force_state(state_name: str):
        if state_name not in states:
            raise HTTPException(400, f"Unknown state: {state_name!r}. Valid: {states}")
        shared.requested_state = state_name
        log.info("State transition requested via UI: → %s", state_name)
        return {"ok": True}

    @app.post("/api/control/record/start")
    async def record_start(save_frames: bool = False):
        if not shared.recording:
            sid = recorder.start_session(save_frames=save_frames)
            shared.recording = True
            shared.recording_session_id = sid
        return {"ok": True, "session_id": shared.recording_session_id}

    @app.post("/api/control/record/stop")
    async def record_stop():
        if shared.recording:
            recorder.stop_session()
            shared.recording = False
        return {"ok": True}

    # ── Recordings ─────────────────────────────────────────────────────────────

    @app.get("/api/recordings")
    async def list_recordings():
        return {"recordings": recorder.list_sessions()}

    @app.get("/api/recordings/{session_id}/events")
    async def recording_events(session_id: str, limit: int = 200):
        return {"events": recorder.get_events(session_id, limit)}

    @app.get("/api/recordings/{session_id}/frames")
    async def recording_frames(session_id: str):
        return {"frame_ids": recorder.get_available_frames(session_id)}

    @app.get("/api/recordings/{session_id}/frame/{frame_id}")
    async def recording_frame(session_id: str, frame_id: int):
        """
        Download a specific saved frame as JPEG.
        Open this URL in a browser, crop the element you want to detect,
        and save it as service/templates/<name>.png.
        """
        data = recorder.get_frame(session_id, frame_id)
        if data is None:
            raise HTTPException(
                404,
                "Frame not found. "
                "Did you start the recording with save_frames=true?",
            )
        return StreamingResponse(
            io.BytesIO(data),
            media_type="image/jpeg",
            headers={"Content-Disposition": f'inline; filename="{session_id}_{frame_id:08d}.jpg"'},
        )

    return app


# ── Runner ─────────────────────────────────────────────────────────────────────

async def serve(app: FastAPI, host: str = "0.0.0.0", port: int = 8080) -> None:
    """Run the FastAPI app inside the existing asyncio event loop."""
    import uvicorn
    config = uvicorn.Config(
        app,
        host      = host,
        port      = port,
        log_level = "warning",
        loop      = "none",    # reuse the already-running event loop
    )
    server = uvicorn.Server(config)
    await server.serve()
