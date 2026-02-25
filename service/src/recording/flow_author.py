"""
service/src/recording/flow_author.py
------------------------------------
Visual flow authoring ("authoring by doing") built on top of the teach recorder.

A flow is a linear sequence of replayable actions (wait / click_match / keypress...).
Stored under recordings/flows/<name>.json so it doesn't depend on states.json.
"""

from __future__ import annotations

import json
import shutil
import time
from pathlib import Path
from typing import Any

from src.recording.teacher import Teacher, _slug


class FlowAuthor(Teacher):
    def __init__(self, flows_dir: Path, template_dir: Path | None = None) -> None:
        # `Teacher` still expects a path for the inherited `_write_actions`; we override it.
        super().__init__(states_path=flows_dir / "_unused_states.json", template_dir=template_dir)
        self._flows_dir = flows_dir

    def stop(self) -> dict[str, Any]:
        if not self._active or not self._target_state:
            return {"saved": False, "reason": "not_teaching", "action_count": 0}

        flow_name = self._target_state
        actions = list(self._actions)
        self._write_actions(flow_name, actions)
        self._move_generated_templates_to_flow_dir(flow_name)

        self._active = False
        self._target_state = None
        self._last_ts = None

        return {
            "saved": True,
            "flow_name": flow_name,
            "action_count": len(actions),
            "generated_templates": list(self._generated_templates),
            "generated_template_count": len(self._generated_templates),
        }

    def _move_generated_templates_to_flow_dir(self, flow_name: str) -> None:
        if self._template_dir is None or not self._generated_templates:
            return

        slug = _slug(flow_name)
        dst_dir = self._template_dir / slug
        try:
            dst_dir.mkdir(parents=True, exist_ok=True)
        except Exception:
            return

        for name in self._generated_templates:
            src = self._template_dir / f"{name}.png"
            dst = dst_dir / f"{name}.png"
            if not src.exists():
                continue
            # Overwrite previous versions when reteaching the same flow.
            try:
                src.replace(dst)
            except Exception:
                continue

    def _write_actions(self, flow_name: str, actions: list[dict[str, Any]]) -> None:  # type: ignore[override]
        self._flows_dir.mkdir(parents=True, exist_ok=True)
        path = self._flow_path(flow_name)

        payload = {
            "name": flow_name,
            "slug": _slug(flow_name),
            "version": 1,
            "saved_at": round(time.time(), 3),
            "action_count": len(actions),
            "actions": actions,
            "generated_templates": list(self._generated_templates),
            "teach_crop_config": self.get_crop_config(),
        }
        path.write_text(json.dumps(payload, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")

    def list_flows(self) -> list[dict[str, Any]]:
        self._flows_dir.mkdir(parents=True, exist_ok=True)
        out: list[dict[str, Any]] = []
        for p in sorted(self._flows_dir.glob("*.json"), reverse=True):
            try:
                raw = json.loads(p.read_text(encoding="utf-8"))
            except Exception:
                continue
            out.append(
                {
                    "name": raw.get("name", p.stem),
                    "slug": raw.get("slug", p.stem),
                    "saved_at": raw.get("saved_at"),
                    "action_count": int(raw.get("action_count", len(raw.get("actions", [])))),
                    "path": str(p),
                }
            )
        return out

    def load_flow(self, flow_name: str) -> dict[str, Any]:
        path = self._flow_path(flow_name)
        if not path.exists():
            raise FileNotFoundError(f"Flow not found: {flow_name!r}")
        raw = json.loads(path.read_text(encoding="utf-8"))
        actions = raw.get("actions", [])
        if not isinstance(actions, list):
            raise ValueError("Invalid flow file: 'actions' must be a list")
        return raw

    def save_flow(self, flow_name: str, actions: list[dict]) -> None:
        """Save (overwrite) an existing flow's action list."""
        path = self._flow_path(flow_name)
        if not path.exists():
            raise FileNotFoundError(f"Flow not found: {flow_name!r}")
        raw = json.loads(path.read_text(encoding="utf-8"))
        raw["actions"] = actions
        raw["action_count"] = len(actions)
        raw["saved_at"] = round(time.time(), 3)
        path.write_text(json.dumps(raw, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")

    def delete_flow(self, flow_name: str) -> None:
        """Remove a saved flow file from disk."""
        path = self._flow_path(flow_name)
        if not path.exists():
            raise FileNotFoundError(f"Flow not found: {flow_name!r}")
        path.unlink()

        # Remove auto-generated teach templates stored under templates/<flow-slug>/.
        # Also cleanup legacy flat files from the previous storage layout.
        if self._template_dir is not None:
            slug = _slug(flow_name)
            flow_tpl_dir = self._template_dir / slug
            if flow_tpl_dir.exists():
                if flow_tpl_dir.is_dir():
                    shutil.rmtree(flow_tpl_dir)
                else:
                    flow_tpl_dir.unlink()

            for legacy_path in self._template_dir.glob(f"teach_{slug}_*.png"):
                try:
                    legacy_path.unlink()
                except FileNotFoundError:
                    pass

    def _flow_path(self, flow_name: str) -> Path:
        return self._flows_dir / f"{_slug(flow_name)}.json"
