"""
service/src/core/circuit_breaker.py
------------------------------------
A simple three-state circuit breaker to prevent infinite error loops.

States
------
CLOSED   → Normal operation.  Failures are counted.
OPEN     → Too many failures.  All calls are rejected immediately.
HALF_OPEN → Cool-down elapsed.  One trial call is allowed:
            - Success → back to CLOSED (reset counter)
            - Failure → back to OPEN (restart cool-down)

Usage
-----
    cb = CircuitBreaker(threshold=10, cooldown=30.0)

    if cb.allow():
        try:
            result = do_work()
            cb.success()
        except Exception:
            cb.failure()
    else:
        log.warning("circuit open — skipping")
"""

from __future__ import annotations

import logging
import time
from enum import Enum, auto

log = logging.getLogger(__name__)


class CBState(Enum):
    CLOSED    = auto()
    OPEN      = auto()
    HALF_OPEN = auto()


class CircuitBreaker:
    def __init__(self, threshold: int = 10, cooldown: float = 30.0) -> None:
        self._threshold  = threshold
        self._cooldown   = cooldown
        self._failures   = 0
        self._state      = CBState.CLOSED
        self._opened_at  = 0.0

    # ── Public interface ───────────────────────────────────────────────────────

    @property
    def state(self) -> CBState:
        return self._state

    def allow(self) -> bool:
        """Return True if the call should be allowed to proceed."""
        if self._state == CBState.CLOSED:
            return True

        if self._state == CBState.OPEN:
            if time.monotonic() - self._opened_at >= self._cooldown:
                log.info("CircuitBreaker: cool-down elapsed → HALF_OPEN")
                self._state = CBState.HALF_OPEN
                return True
            return False

        # HALF_OPEN — allow one trial
        return True

    def success(self) -> None:
        """Report a successful call.  Resets the breaker."""
        if self._state != CBState.CLOSED:
            log.info("CircuitBreaker: trial succeeded → CLOSED")
        self._failures = 0
        self._state    = CBState.CLOSED

    def failure(self) -> None:
        """Report a failed call.  May open the circuit."""
        self._failures += 1

        if self._state == CBState.HALF_OPEN:
            log.warning("CircuitBreaker: trial failed → OPEN (cool-down reset)")
            self._trip()
            return

        if self._failures >= self._threshold:
            log.error(
                "CircuitBreaker: %d consecutive failures → OPEN",
                self._failures,
            )
            self._trip()

    def reset(self) -> None:
        """Force-reset to CLOSED (e.g. after human intervention)."""
        self._failures = 0
        self._state    = CBState.CLOSED

    # ── Internal ───────────────────────────────────────────────────────────────

    def _trip(self) -> None:
        self._state     = CBState.OPEN
        self._opened_at = time.monotonic()

    def __repr__(self) -> str:
        return (
            f"CircuitBreaker(state={self._state.name}, "
            f"failures={self._failures}/{self._threshold})"
        )
