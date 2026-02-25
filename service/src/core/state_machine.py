"""
service/src/core/state_machine.py
---------------------------------
A generic, data-driven finite state machine with built-in safety mechanisms:

  • Per-state timeout         → transition to ERROR if a state hangs
  • Per-state iteration cap   → prevent infinite loops on stuck detection
  • Transition priority       → first matching condition wins
  • History                   → last N state changes recorded for debugging

Defining states
---------------
States are defined as a dict[str, StateDefinition].  Users only need to
subclass GameStateMachine (or use it directly) and supply the config.

Example
-------
    from src.core.state_machine import StateMachine, StateDefinition, Transition

    sm = StateMachine(
        states={
            "idle": StateDefinition(
                timeout=60.0,
                max_iterations=500,
                transitions=[
                    Transition(condition="main_menu_detected", next_state="main_menu", priority=10),
                    Transition(condition="hub_detected",       next_state="hub",       priority=5),
                ],
            ),
            "main_menu": StateDefinition(...),
            ...
        },
        initial_state="idle",
        error_state="error",
    )

    detections = {"main_menu_detected": True, "hub_detected": False}
    sm.update(detections)   # may trigger a transition
    actions = sm.pending_actions()
"""

from __future__ import annotations

import logging
import time
from collections import deque
from dataclasses import dataclass, field
from typing import Callable, Deque

log = logging.getLogger(__name__)


# ── Data model ─────────────────────────────────────────────────────────────────

@dataclass
class Transition:
    """A single edge in the state graph."""
    condition:  str           # key in the detection dict that must be True
    next_state: str
    priority:   int   = 0    # higher = checked first
    # Optional callback on transition; receives (from_state, to_state)
    on_enter:   Callable[[str, str], None] | None = field(default=None, repr=False)


@dataclass
class StateDefinition:
    """Configuration for a single state node."""
    transitions:      list[Transition]
    timeout:          float = 60.0    # seconds — max time allowed in this state
    max_iterations:   int   = 300     # max frames processed before forced ERROR
    # Actions to emit every tick while in this state (static list of action dicts)
    tick_actions:     list[dict] = field(default_factory=list)
    # Actions emitted once on entering this state
    entry_actions:    list[dict] = field(default_factory=list)


@dataclass
class StateHistory:
    state:      str
    entered_at: float
    reason:     str     # condition name that triggered the transition


# ── State machine ──────────────────────────────────────────────────────────────

class StateMachine:
    """
    Generic finite state machine.

    Thread-safety: NOT thread-safe.  Call update() from a single asyncio task.
    """

    HISTORY_SIZE = 50

    def __init__(
        self,
        states:        dict[str, StateDefinition],
        initial_state: str,
        error_state:   str = "error",
    ) -> None:
        if initial_state not in states:
            raise ValueError(f"Initial state '{initial_state}' not in state definitions.")

        self._states         = states
        self._error_state    = error_state
        self._initial_state  = initial_state   # used for auto-recovery from error
        self._current        = initial_state
        self._entered_at     = time.monotonic()
        self._iterations     = 0
        self._history: Deque[StateHistory] = deque(maxlen=self.HISTORY_SIZE)
        self._pending_actions: list[dict]  = []

        # Emit entry actions for the initial state
        self._emit_entry_actions(initial_state)
        log.info("StateMachine: initial state = %s", initial_state)

    # ── Public API ─────────────────────────────────────────────────────────────

    @property
    def state(self) -> str:
        return self._current

    @property
    def iterations(self) -> int:
        return self._iterations

    @property
    def time_in_state(self) -> float:
        return time.monotonic() - self._entered_at

    def update(self, detections: dict[str, bool]) -> None:
        """
        Drive the state machine forward one tick.

        :param detections: mapping of condition-name → bool,
                           produced by the Detector.
        """
        if self._current == self._error_state:
            # Auto-recover to initial state when the error timeout expires.
            # The timeout on the "error" StateDefinition controls how long we wait.
            defn = self._get_defn(self._current)
            self._iterations += 1
            if self.time_in_state > defn.timeout:
                log.info(
                    "StateMachine: error auto-recovery after %.1fs → %s",
                    self.time_in_state, self._initial_state,
                )
                self._transition(self._current, self._initial_state, reason="error_recovery")
            return

        defn = self._get_defn(self._current)
        self._iterations += 1

        # ① Safety: per-state timeout
        if self.time_in_state > defn.timeout:
            log.error(
                "StateMachine: state '%s' timed out after %.1fs → ERROR",
                self._current, self.time_in_state,
            )
            self._transition(self._current, self._error_state, reason="timeout")
            return

        # ② Safety: iteration cap (anti-infinite-loop)
        if self._iterations > defn.max_iterations:
            log.error(
                "StateMachine: state '%s' exceeded max_iterations (%d) → ERROR",
                self._current, defn.max_iterations,
            )
            self._transition(self._current, self._error_state, reason="max_iterations")
            return

        # ③ Evaluate transitions (sorted by priority desc, then declaration order)
        for t in sorted(defn.transitions, key=lambda x: x.priority, reverse=True):
            if detections.get(t.condition, False):
                log.info(
                    "StateMachine: '%s' → '%s'  (condition: %s)",
                    self._current, t.next_state, t.condition,
                )
                if t.on_enter:
                    try:
                        t.on_enter(self._current, t.next_state)
                    except Exception:
                        log.exception("Transition callback raised an exception")
                self._transition(self._current, t.next_state, reason=t.condition)
                return

        # ④ No transition — emit tick actions
        self._pending_actions.extend(defn.tick_actions)

    def pending_actions(self) -> list[dict]:
        """Consume and return actions accumulated since last call."""
        actions, self._pending_actions = self._pending_actions, []
        return actions

    def force_state(self, state: str, reason: str = "manual") -> None:
        """Force an immediate transition (useful for testing / recovery)."""
        if state not in self._states:
            raise ValueError(f"Unknown state: {state!r}")
        self._transition(self._current, state, reason=reason)

    def reset(self, initial_state: str | None = None) -> None:
        """Reset to initial or specified state (clears error)."""
        target = initial_state or list(self._states.keys())[0]
        self._transition(self._current, target, reason="reset")

    @property
    def history(self) -> list[StateHistory]:
        return list(self._history)

    # ── Internal ───────────────────────────────────────────────────────────────

    def _transition(self, from_state: str, to_state: str, reason: str) -> None:
        self._history.append(StateHistory(
            state=from_state, entered_at=self._entered_at, reason=reason,
        ))
        self._current    = to_state
        self._entered_at = time.monotonic()
        self._iterations = 0
        self._pending_actions.clear()
        self._emit_entry_actions(to_state)

    def _emit_entry_actions(self, state: str) -> None:
        defn = self._get_defn(state)
        self._pending_actions.extend(defn.entry_actions)

    def _get_defn(self, state: str) -> StateDefinition:
        defn = self._states.get(state)
        if defn is None:
            raise KeyError(f"StateMachine: unknown state '{state}'")
        return defn

    def __repr__(self) -> str:
        return (
            f"StateMachine(state={self._current!r}, "
            f"iter={self._iterations}, t={self.time_in_state:.1f}s)"
        )
