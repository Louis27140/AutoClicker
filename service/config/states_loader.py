"""
config/states_loader.py
-----------------------
Parse a JSON workflow file into StateMachine-ready data structures.

Hot-reload: call load_states(path) again at runtime; rebuild the
StateMachine with the returned values without restarting the container.
"""

from __future__ import annotations

import json
import logging
from pathlib import Path

from src.core.state_machine import StateDefinition, Transition

log = logging.getLogger(__name__)


def load_states(path: Path) -> tuple[dict[str, StateDefinition], str]:
    """
    Parse *path* (JSON) and return (states_dict, initial_state_name).

    JSON schema (all fields optional except state name keys):
    {
      "initial_state": "unknown",
      "states": {
        "<name>": {
          "timeout":        <float, default 60>,
          "max_iterations": <int,   default 300>,
          "transitions": [
            {
              "condition":  "<template_name>_detected",
              "next_state": "<name>",
              "priority":   <int, default 0>
            }
          ],
          "tick_actions":  [ <action_dict>, ... ],
          "entry_actions": [ <action_dict>, ... ]
        }
      }
    }
    """
    raw = json.loads(path.read_text(encoding="utf-8"))

    initial_state: str = raw.get("initial_state", "unknown")
    states: dict[str, StateDefinition] = {}

    for name, defn in raw.get("states", {}).items():
        if name.startswith("_"):
            continue  # skip comment keys

        transitions = [
            Transition(
                condition  = t["condition"],
                next_state = t["next_state"],
                priority   = int(t.get("priority", 0)),
            )
            for t in defn.get("transitions", [])
            if not t.get("_comment")
        ]

        states[name] = StateDefinition(
            transitions    = transitions,
            timeout        = float(defn.get("timeout",        60.0)),
            max_iterations = int(defn.get("max_iterations",   300)),
            tick_actions   = [a for a in defn.get("tick_actions",  []) if not isinstance(a, str)],
            entry_actions  = [a for a in defn.get("entry_actions", []) if not isinstance(a, str)],
        )

    if initial_state not in states:
        raise ValueError(
            f"initial_state={initial_state!r} not found in states: {list(states)}"
        )

    log.info(
        "States loaded from %s: %d states, initial=%s",
        path, len(states), initial_state,
    )
    return states, initial_state
