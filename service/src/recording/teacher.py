"""
service/src/recording/teacher.py
--------------------------------
Teach-mode recorder ("authoring by doing").

Captures manual user input events streamed by the agent and stores them as a
replayable `entry_actions` sequence for a target FSM state in `states.json`.
"""

from __future__ import annotations

import json
import re
import time
from collections import deque
from pathlib import Path
from typing import Any

import cv2
import numpy as np


class Teacher:
    def __init__(self, states_path: Path, template_dir: Path | None = None) -> None:
        self._states_path = states_path
        self._template_dir = template_dir
        self._active = False
        self._target_state: str | None = None
        self._last_ts: float | None = None
        self._actions: list[dict[str, Any]] = []
        self._preview: deque[dict[str, Any]] = deque(maxlen=30)
        self._latest_frame_bgr: np.ndarray | None = None
        self._template_seq = 0
        self._generated_templates: list[str] = []
        self._crop_config: dict[str, Any] = {
            # contour_then_manual: try contour first, fallback to manual crop
            # manual_only: always use the manual crop around the click
            # contour_only: never use manual crop
            "strategy": "contour_then_manual",
            # Manual crop size around the click, expressed as ratios of frame size.
            "width_ratio": 0.14,
            "height_ratio": 0.09,
            # Where the click sits inside the crop (0..1). Example:
            # anchor_x=0.85 captures more content on the left side of the click.
            "anchor_x": 0.5,
            "anchor_y": 0.5,
            # Post-process the final training crop into a larger square to keep
            # surrounding context (helps disambiguate duplicated UI labels).
            "square_crop": True,
            "square_expand": 1.35,
            "square_min_ratio": 0.12,
            # Replay target for click_match:
            # - match_center: click the center of the detected template
            # - recorded_click: click the same relative point as during teaching
            # - recorded_click_json: skip visual matching at replay and click the
            #   recorded absolute coords using only the JSON timing sequence
            "click_target": "match_center",
        }

    @property
    def is_teaching(self) -> bool:
        return self._active

    @property
    def target_state(self) -> str | None:
        return self._target_state

    @property
    def action_count(self) -> int:
        return len(self._actions)

    @property
    def preview(self) -> list[dict[str, Any]]:
        return list(self._preview)

    @property
    def generated_templates(self) -> list[str]:
        return list(self._generated_templates)

    def get_crop_config(self) -> dict[str, Any]:
        cfg = dict(self._crop_config)
        for key in (
            "width_ratio", "height_ratio",
            "anchor_x", "anchor_y",
            "square_expand", "square_min_ratio",
        ):
            cfg[key] = round(float(cfg[key]), 4)
        return cfg

    def update_crop_config(
        self,
        *,
        strategy: str | None = None,
        width_ratio: float | None = None,
        height_ratio: float | None = None,
        anchor_x: float | None = None,
        anchor_y: float | None = None,
        square_crop: bool | None = None,
        square_expand: float | None = None,
        square_min_ratio: float | None = None,
        click_target: str | None = None,
    ) -> dict[str, Any]:
        if strategy is not None:
            strategy = str(strategy).strip().lower()
            allowed = {"contour_then_manual", "manual_only", "contour_only"}
            if strategy not in allowed:
                raise ValueError(f"Invalid crop strategy: {strategy!r} (allowed: {sorted(allowed)})")
            self._crop_config["strategy"] = strategy

        if width_ratio is not None:
            self._crop_config["width_ratio"] = _clamp(width_ratio, 0.02, 0.8)
        if height_ratio is not None:
            self._crop_config["height_ratio"] = _clamp(height_ratio, 0.02, 0.8)
        if anchor_x is not None:
            self._crop_config["anchor_x"] = _clamp(anchor_x, 0.0, 1.0)
        if anchor_y is not None:
            self._crop_config["anchor_y"] = _clamp(anchor_y, 0.0, 1.0)
        if square_crop is not None:
            self._crop_config["square_crop"] = bool(square_crop)
        if square_expand is not None:
            self._crop_config["square_expand"] = _clamp(square_expand, 1.0, 4.0)
        if square_min_ratio is not None:
            self._crop_config["square_min_ratio"] = _clamp(square_min_ratio, 0.02, 0.8)
        if click_target is not None:
            click_target = str(click_target).strip().lower()
            allowed_targets = {"match_center", "recorded_click", "recorded_click_json"}
            if click_target not in allowed_targets:
                raise ValueError(
                    f"Invalid click_target: {click_target!r} (allowed: {sorted(allowed_targets)})"
                )
            self._crop_config["click_target"] = click_target

        return self.get_crop_config()

    def update_latest_frame(self, frame_bgr: np.ndarray) -> None:
        if not self._active:
            return
        # Keep a copy because the caller reuses/mutates frame arrays across ticks.
        self._latest_frame_bgr = frame_bgr.copy()

    def start(self, state_name: str) -> None:
        if not state_name:
            raise ValueError("state_name is required")
        self._active = True
        self._target_state = state_name
        self._last_ts = None
        self._actions.clear()
        self._preview.clear()
        self._template_seq = 0
        self._generated_templates.clear()

    def stop(self) -> dict[str, Any]:
        if not self._active or not self._target_state:
            return {"saved": False, "reason": "not_teaching", "action_count": 0}

        target_state = self._target_state
        actions = list(self._actions)
        self._write_actions(target_state, actions)

        self._active = False
        self._target_state = None
        self._last_ts = None

        return {
            "saved": True,
            "state": target_state,
            "action_count": len(actions),
            "generated_templates": list(self._generated_templates),
            "generated_template_count": len(self._generated_templates),
        }

    def record_user_input(self, msg: dict[str, Any]) -> list[dict[str, Any]]:
        """
        Convert a streamed user_input message into replayable FSM actions.
        Returns the list of actions added (may include an auto-inserted wait).
        """
        if not self._active:
            return []

        action = self._to_action(msg)
        if action is None:
            return []

        ts = float(msg.get("timestamp", time.monotonic()))
        added: list[dict[str, Any]] = []

        if self._last_ts is not None:
            dt = ts - self._last_ts
            if dt > 0.03:
                wait_action = {"action": "wait", "duration": round(dt, 3)}
                self._actions.append(wait_action)
                self._preview.append(wait_action)
                added.append(wait_action)

        self._last_ts = ts
        self._actions.append(action)
        self._preview.append(action)
        added.append(action)
        return added

    def _to_action(self, msg: dict[str, Any]) -> dict[str, Any] | None:
        kind = str(msg.get("action", ""))
        if kind == "click":
            return self._to_click_action(msg)
        if kind == "keypress":
            key = str(msg.get("key", "")).strip()
            if not key:
                return None
            return {
                "action": "keypress",
                "key": key,
                "duration": round(max(0.01, float(msg.get("duration", 0.05))), 3),
            }
        if kind == "scroll":
            return {
                "action": "scroll",
                "x": round(_clamp01(msg.get("x", 0.0)), 4),
                "y": round(_clamp01(msg.get("y", 0.0)), 4),
                "dx": int(msg.get("dx", 0)),
            }
        return None

    def _to_click_action(self, msg: dict[str, Any]) -> dict[str, Any]:
        x = _clamp01(msg.get("x", 0.0))
        y = _clamp01(msg.get("y", 0.0))
        button = str(msg.get("button", "left"))
        duration = round(max(0.01, float(msg.get("duration", 0.05))), 3)

        # Prefer template-driven replay (click_match) whenever we can extract a crop
        # around the clicked UI element. This is much more robust than raw coords.
        template = self._extract_and_save_template(x, y)
        if template:
            click_target = str(self._crop_config.get("click_target", "match_center"))
            return {
                "action": "click_match",
                "match": template["name"],
                "button": button,
                "duration": duration,
                "click_target": click_target,
                # Keep absolute normalized coords as a runtime fallback and for
                # JSON-timing/no-CV replay mode.
                "x": round(x, 4),
                "y": round(y, 4),
                "offset_x": round(float(template["offset_x"]), 4),
                "offset_y": round(float(template["offset_y"]), 4),
            }

        return {
            "action": "click",
            "x": round(x, 4),
            "y": round(y, 4),
            "button": button,
            "duration": duration,
        }

    def _write_actions(self, state_name: str, actions: list[dict[str, Any]]) -> None:
        raw = json.loads(self._states_path.read_text(encoding="utf-8"))
        states = raw.setdefault("states", {})
        if state_name not in states:
            raise ValueError(f"Unknown state in states.json: {state_name!r}")

        states[state_name]["entry_actions"] = actions
        self._states_path.write_text(
            json.dumps(raw, indent=2, ensure_ascii=False) + "\n",
            encoding="utf-8",
        )

    def _extract_and_save_template(self, norm_x: float, norm_y: float) -> dict[str, float | str] | None:
        if self._template_dir is None or self._latest_frame_bgr is None or not self._target_state:
            return None

        frame = self._latest_frame_bgr
        fh, fw = frame.shape[:2]
        if fh <= 0 or fw <= 0:
            return None

        px = int(round(norm_x * (fw - 1)))
        py = int(round(norm_y * (fh - 1)))
        if px < 0 or py < 0 or px >= fw or py >= fh:
            return None

        strategy = str(self._crop_config.get("strategy", "contour_then_manual"))
        rect = None
        if strategy != "manual_only":
            rect = self._find_click_contour_rect(frame, px, py)
        if rect is None and strategy != "contour_only":
            rect = self._fallback_click_rect(fw, fh, px, py)
        if rect is None:
            return None

        x, y, w, h = rect
        x, y, w, h = self._finalize_training_crop_rect(fw, fh, px, py, x, y, w, h)
        if w < 8 or h < 8:
            return None

        crop = frame[y:y + h, x:x + w]
        if crop.size == 0:
            return None

        self._template_dir.mkdir(parents=True, exist_ok=True)

        safe_state = _slug(self._target_state)

        stem = f"teach_{safe_state}_{self._template_seq:03d}"
        self._template_seq += 1
        path = self._template_dir / f"{stem}.png"
        while path.exists():
            stem = f"teach_{safe_state}_{self._template_seq:03d}"
            self._template_seq += 1
            path = self._template_dir / f"{stem}.png"

        ok = cv2.imwrite(str(path), crop)
        if not ok:
            return None

        offset_x = _clamp((px - x) / max(w, 1), 0.0, 1.0)
        offset_y = _clamp((py - y) / max(h, 1), 0.0, 1.0)

        self._generated_templates.append(stem)
        return {
            "name": stem,
            "offset_x": offset_x,
            "offset_y": offset_y,
        }

    def _find_click_contour_rect(
        self,
        frame_bgr: np.ndarray,
        px: int,
        py: int,
    ) -> tuple[int, int, int, int] | None:
        fh, fw = frame_bgr.shape[:2]
        radius = int(max(60, min(fw, fh) * 0.14))

        x1 = max(0, px - radius)
        y1 = max(0, py - radius)
        x2 = min(fw, px + radius)
        y2 = min(fh, py + radius)
        if x2 - x1 < 10 or y2 - y1 < 10:
            return None

        roi = frame_bgr[y1:y2, x1:x2]
        gray = cv2.cvtColor(roi, cv2.COLOR_BGR2GRAY)
        blur = cv2.GaussianBlur(gray, (5, 5), 0)
        edges = cv2.Canny(blur, 40, 130)
        edges = cv2.dilate(edges, np.ones((3, 3), dtype=np.uint8), iterations=1)

        contours, _ = cv2.findContours(edges, cv2.RETR_EXTERNAL, cv2.CHAIN_APPROX_SIMPLE)
        if not contours:
            return None

        best: tuple[int, int, int, int, int] | None = None  # (area, gx, gy, w, h)
        for c in contours:
            rx, ry, rw, rh = cv2.boundingRect(c)
            if rw < 12 or rh < 12:
                continue
            if rw > fw * 0.8 or rh > fh * 0.5:
                continue

            gx = x1 + rx
            gy = y1 + ry
            if not (gx <= px <= gx + rw and gy <= py <= gy + rh):
                continue

            area = rw * rh
            aspect = max(rw / max(rh, 1), rh / max(rw, 1))
            if aspect > 12:
                continue

            if best is None or area < best[0]:
                best = (area, gx, gy, rw, rh)

        if best is None:
            return None

        _, gx, gy, rw, rh = best
        pad = 4
        x = max(0, gx - pad)
        y = max(0, gy - pad)
        w = min(fw - x, rw + 2 * pad)
        h = min(fh - y, rh + 2 * pad)
        return x, y, w, h

    def _fallback_click_rect(self, fw: int, fh: int, px: int, py: int) -> tuple[int, int, int, int]:
        # Configurable manual crop around the click. This is useful for
        # "hover" cases where contour extraction grabs the cursor/glow.
        width_ratio = float(self._crop_config.get("width_ratio", 0.14))
        height_ratio = float(self._crop_config.get("height_ratio", 0.09))
        anchor_x = float(self._crop_config.get("anchor_x", 0.5))
        anchor_y = float(self._crop_config.get("anchor_y", 0.5))

        w = int(max(20, min(fw, round(fw * width_ratio))))
        h = int(max(12, min(fh, round(fh * height_ratio))))

        x = int(round(px - anchor_x * w))
        y = int(round(py - anchor_y * h))
        x = max(0, min(fw - w, x))
        y = max(0, min(fh - h, y))
        return x, y, w, h

    def _finalize_training_crop_rect(
        self,
        fw: int,
        fh: int,
        px: int,
        py: int,
        x: int,
        y: int,
        w: int,
        h: int,
    ) -> tuple[int, int, int, int]:
        """
        Normalize the extracted template crop for training.

        We intentionally enlarge to a square around the click to preserve more
        UI context (background panel edges, neighboring glyphs), which helps
        differentiate duplicated buttons/items that share the same label/icon.
        """
        if w <= 0 or h <= 0:
            return x, y, w, h

        if not bool(self._crop_config.get("square_crop", True)):
            return x, y, w, h

        anchor_x = float(self._crop_config.get("anchor_x", 0.5))
        anchor_y = float(self._crop_config.get("anchor_y", 0.5))
        square_expand = float(self._crop_config.get("square_expand", 1.35))
        square_min_ratio = float(self._crop_config.get("square_min_ratio", 0.12))

        side = int(round(max(w, h) * max(1.0, square_expand)))
        side = max(side, int(round(min(fw, fh) * square_min_ratio)))
        side = max(16, side)
        side = min(side, fw, fh)

        sx = int(round(px - anchor_x * side))
        sy = int(round(py - anchor_y * side))
        sx = max(0, min(fw - side, sx))
        sy = max(0, min(fh - side, sy))
        return sx, sy, side, side


def _clamp01(v: Any) -> float:
    x = float(v)
    if x < 0.0:
        return 0.0
    if x > 1.0:
        return 1.0
    return x


def _clamp(v: Any, lo: float, hi: float) -> float:
    x = float(v)
    if x < lo:
        return lo
    if x > hi:
        return hi
    return x


def _slug(value: str) -> str:
    s = re.sub(r"[^a-zA-Z0-9_]+", "_", value.strip().lower())
    s = re.sub(r"_+", "_", s).strip("_")
    return s or "state"
