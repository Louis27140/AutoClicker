"""
service/src/services/action_planner.py
---------------------------------------
Maps (current_state, pending_actions, detected_matches) → ActionCommand list.

This is the brain of the automation:
  • Static actions come from StateDefinition.entry_actions / tick_actions
    (already in the format the protocol expects — just pass them through).
  • Dynamic actions are computed here when you need to click on a *detected*
    element whose position changes frame-to-frame.

Keeping the planner separate from the state machine makes it easy to unit-test
action generation without running the full WebSocket pipeline.

Usage
-----
    planner = ActionPlanner()
    actions = planner.resolve(
        state_actions  = sm.pending_actions(),   # static list from state machine
        matches        = detector.detect_with_locations(frame),
        current_state  = sm.state,
    )
    # actions is a list of dicts conforming to ActionCommand in protocol.py
"""

from __future__ import annotations

import logging
import time
from dataclasses import asdict

from shared.protocol import ActionCommand, ActionType, MsgType
from src.services.detector import TemplateMatch

log = logging.getLogger(__name__)


class ActionPlanner:
    """
    Translates state machine outputs and detector matches into wire-ready
    ActionCommand dicts.

    Extend this class to add custom logic (e.g. "click the first inventory
    slot that matches template X").
    """

    def resolve(
        self,
        state_actions: list[dict],
        matches:       list[TemplateMatch],
        current_state: str,
        frame_id:      int = 0,
    ) -> list[dict]:
        """
        Returns a list of ActionCommand dicts ready to send to the agent.

        Priority:
          1. Static entry/tick actions from the state machine (already formatted).
          2. Dynamic click actions derived from detected template locations.
        """
        results: list[dict] = []

        # ── 1. Static actions ──────────────────────────────────────────────────
        for raw in state_actions:
            cmd = self._normalise(raw, frame_id)
            if cmd:
                results.append(cmd)

        # ── 2. Dynamic click on detected elements ──────────────────────────────
        # Example: if a state_action says {"action": "click_match", "match": "accept_btn"}
        # find the detected match and emit a real click at its centre.
        for raw in state_actions:
            if raw.get("action") == "click_match":
                mode = str(raw.get("click_target", "match_center")).strip().lower()
                if mode == "recorded_click_json":
                    results.append(asdict(ActionCommand(
                        type     = MsgType.ACTION,
                        action   = ActionType.CLICK,
                        x        = max(0.0, min(1.0, float(raw.get("x", 0.0)))),
                        y        = max(0.0, min(1.0, float(raw.get("y", 0.0)))),
                        button   = str(raw.get("button", "left")),
                        duration = float(raw.get("duration", 0.05)),
                        frame_id = frame_id,
                    )))
                    continue

                match_name = raw.get("match", "")
                m = self._find_match(matches, match_name)
                if m:
                    click_x, click_y = self._resolve_click_match_target(raw, m)
                    results.append(asdict(ActionCommand(
                        type     = MsgType.ACTION,
                        action   = ActionType.CLICK,
                        x        = click_x,
                        y        = click_y,
                        button   = str(raw.get("button", "left")),
                        duration = float(raw.get("duration", 0.05)),
                        frame_id = frame_id,
                    )))
                else:
                    log.debug("click_match: '%s' not in current detections", match_name)

        return results

    # ── Helpers ────────────────────────────────────────────────────────────────

    @staticmethod
    def _normalise(raw: dict, frame_id: int) -> dict | None:
        """
        Ensure a raw action dict is a valid ActionCommand.
        Skips pseudo-actions (e.g. "click_match") handled separately.
        """
        action = raw.get("action", "noop")
        if action == "click_match":
            return None   # handled by dynamic pass above

        return {
            "type":     raw.get("type",     MsgType.ACTION),
            "action":   action,
            "x":        float(raw.get("x",   0.0)),
            "y":        float(raw.get("y",   0.0)),
            "button":   raw.get("button",   "left"),
            "key":      raw.get("key",      ""),
            "duration": float(raw.get("duration", 0.05)),
            "dx":       int(raw.get("dx",   0)),
            "frame_id": frame_id,
        }

    @staticmethod
    def _find_match(matches: list[TemplateMatch], name: str) -> TemplateMatch | None:
        for m in matches:
            if m.name == name:
                return m
        return None

    @staticmethod
    def _resolve_click_match_target(raw: dict, m: TemplateMatch) -> tuple[float, float]:
        """
        `click_match` can click:
          - the detected template center (default, legacy behavior)
          - the recorded relative click point inside the template crop
        """
        mode = str(raw.get("click_target", "match_center")).strip().lower()
        if mode == "recorded_click":
            try:
                ox = float(raw.get("offset_x", 0.5))
                oy = float(raw.get("offset_y", 0.5))
            except Exception:
                ox, oy = 0.5, 0.5
            ox = max(0.0, min(1.0, ox))
            oy = max(0.0, min(1.0, oy))
            x = m.x + m.w * ox
            y = m.y + m.h * oy
            return (max(0.0, min(1.0, x)), max(0.0, min(1.0, y)))

        return (m.center_x, m.center_y)


# ── Convenience factory ────────────────────────────────────────────────────────

def make_click(x: float, y: float, frame_id: int = 0, duration: float = 0.05) -> dict:
    """Shorthand for creating a normalised click action dict."""
    return asdict(ActionCommand(
        type=MsgType.ACTION, action=ActionType.CLICK,
        x=x, y=y, duration=duration, frame_id=frame_id,
    ))

def make_keypress(key: str, frame_id: int = 0, duration: float = 0.05) -> dict:
    return asdict(ActionCommand(
        type=MsgType.ACTION, action=ActionType.KEYPRESS,
        key=key, duration=duration, frame_id=frame_id,
    ))

def make_wait(duration: float, frame_id: int = 0) -> dict:
    return asdict(ActionCommand(
        type=MsgType.ACTION, action=ActionType.WAIT,
        duration=duration, frame_id=frame_id,
    ))
