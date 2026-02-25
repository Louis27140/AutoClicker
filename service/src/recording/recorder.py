"""
service/src/recording/recorder.py
-----------------------------------
Records automation sessions to disk.

Session layout
--------------
  recordings/<YYYY-MM-DD_HH-MM-SS>/
    meta.json       — session metadata (settings, timestamps)
    events.jsonl    — append-only chronological event log
    frames/         — raw JPEG frames (only when save_frames=True)

Event types written to events.jsonl
------------------------------------
  session_start     — emitted once when recording begins
  frame             — one per processed frame: state + detections
  action            — one per action sent to the agent
  state_change      — emitted on every FSM transition
  session_end       — emitted on stop, with duration and totals

Workflow for template creation
-------------------------------
  1. Start a recording session with save_frames=True (via UI or API).
  2. Navigate the game to the screen where the element appears.
  3. Stop recording.
  4. Browse  GET /api/recordings/<session_id>/frame/<frame_id>
     in a browser — this downloads the raw frame as JPEG.
  5. Crop the target element in any image editor.
  6. Save as service/templates/<name>.png.
  7. Hit  POST /api/control/reload_templates  (or restart the service).
"""

from __future__ import annotations

import json
import logging
import time
from datetime import datetime
from pathlib import Path

log = logging.getLogger(__name__)


class Recorder:
    def __init__(
        self,
        base_dir: Path,
        save_frames: bool = False,
        frame_every_n: int = 5,   # save every Nth frame to limit disk usage
    ) -> None:
        self._base_dir    = base_dir
        self._save_frames = save_frames
        self._frame_every_n = frame_every_n

        self._session_dir: Path | None = None
        self._events_fh   = None          # open file handle for events.jsonl
        self._frame_count = 0
        self._action_count = 0
        self._session_start = 0.0
        self._is_recording  = False

    # ── Properties ─────────────────────────────────────────────────────────────

    @property
    def is_recording(self) -> bool:
        return self._is_recording

    @property
    def session_id(self) -> str | None:
        return self._session_dir.name if self._session_dir else None

    # ── Session lifecycle ──────────────────────────────────────────────────────

    def start_session(
        self,
        save_frames: bool | None = None,
        metadata: dict | None = None,
    ) -> str:
        """
        Start a new recording session.  Returns the session ID (directory name).
        If a session is already running it is stopped first.
        """
        if self._is_recording:
            self.stop_session()

        if save_frames is not None:
            self._save_frames = save_frames

        session_id = datetime.now().strftime("%Y-%m-%d_%H-%M-%S")
        self._session_dir = self._base_dir / session_id
        self._session_dir.mkdir(parents=True, exist_ok=True)

        if self._save_frames:
            (self._session_dir / "frames").mkdir(exist_ok=True)

        meta = {
            "session_id":   session_id,
            "started_at":   time.time(),
            "save_frames":  self._save_frames,
            "frame_every_n": self._frame_every_n,
            **(metadata or {}),
        }
        (self._session_dir / "meta.json").write_text(json.dumps(meta, indent=2))

        self._events_fh    = open(self._session_dir / "events.jsonl", "a", buffering=1)
        self._session_start = time.time()
        self._frame_count  = 0
        self._action_count = 0
        self._is_recording  = True

        self._write({"type": "session_start", "session_id": session_id})
        log.info("Recording started → %s  (save_frames=%s)", session_id, self._save_frames)
        return session_id

    def stop_session(self) -> None:
        """Stop the current session and flush the event log."""
        if not self._is_recording:
            return

        duration = time.time() - self._session_start
        self._write({
            "type":          "session_end",
            "duration_sec":  round(duration, 2),
            "total_frames":  self._frame_count,
            "total_actions": self._action_count,
        })

        if self._events_fh:
            self._events_fh.close()
            self._events_fh = None

        log.info(
            "Recording stopped → %s  (%.1fs, %d frames, %d actions)",
            self.session_id, duration, self._frame_count, self._action_count,
        )
        self._is_recording = False

    # ── Event recording ────────────────────────────────────────────────────────

    def record_frame(
        self,
        frame_id: int,
        state: str,
        detections: list,
        raw_jpeg: bytes | None = None,
    ) -> None:
        """Log a processed frame and optionally save it to disk."""
        if not self._is_recording:
            return

        self._frame_count += 1
        self._write({
            "type":       "frame",
            "frame_id":   frame_id,
            "state":      state,
            "detections": [
                {
                    "name":  d.name,
                    "score": round(d.score, 3),
                    "x":     round(d.x, 4),
                    "y":     round(d.y, 4),
                    "w":     round(d.w, 4),
                    "h":     round(d.h, 4),
                }
                for d in detections
            ],
        })

        if self._save_frames and raw_jpeg and self._frame_count % self._frame_every_n == 0:
            path = self._session_dir / "frames" / f"{frame_id:08d}.jpg"
            path.write_bytes(raw_jpeg)

    def record_action(self, frame_id: int, action: dict) -> None:
        if not self._is_recording:
            return
        self._action_count += 1
        self._write({"type": "action", "frame_id": frame_id, "action": action})

    def record_state_change(self, from_state: str, to_state: str, reason: str) -> None:
        if not self._is_recording:
            return
        self._write({
            "type":   "state_change",
            "from":   from_state,
            "to":     to_state,
            "reason": reason,
        })

    # ── Query API (used by the web UI) ─────────────────────────────────────────

    def list_sessions(self) -> list[dict]:
        """Return metadata for all saved sessions, newest first."""
        sessions: list[dict] = []
        if not self._base_dir.exists():
            return sessions
        for d in sorted(self._base_dir.iterdir(), reverse=True):
            meta_file = d / "meta.json"
            if meta_file.exists():
                try:
                    sessions.append(json.loads(meta_file.read_text()))
                except Exception:
                    pass
        return sessions

    def get_events(self, session_id: str, limit: int = 200) -> list[dict]:
        """Return the last `limit` events from a session log."""
        path = self._base_dir / session_id / "events.jsonl"
        if not path.exists():
            return []
        events: list[dict] = []
        for line in path.read_text().splitlines()[-limit:]:
            try:
                events.append(json.loads(line))
            except Exception:
                pass
        return events

    def get_frame(self, session_id: str, frame_id: int) -> bytes | None:
        """Return raw JPEG bytes for a saved frame, or None if not found."""
        path = self._base_dir / session_id / "frames" / f"{frame_id:08d}.jpg"
        return path.read_bytes() if path.exists() else None

    def get_available_frames(self, session_id: str) -> list[int]:
        """List all saved frame IDs in a session."""
        frames_dir = self._base_dir / session_id / "frames"
        if not frames_dir.exists():
            return []
        return sorted(
            int(p.stem)
            for p in frames_dir.glob("*.jpg")
        )

    # ── Internal ───────────────────────────────────────────────────────────────

    def _write(self, event: dict) -> None:
        event.setdefault("timestamp", round(time.time(), 3))
        if self._events_fh:
            self._events_fh.write(json.dumps(event) + "\n")
