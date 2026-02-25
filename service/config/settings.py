"""
service/config/settings.py
--------------------------
All service configuration loaded from environment variables.
Defaults are production-safe conservative values.
"""

from __future__ import annotations

import os
from dataclasses import dataclass, field
from pathlib import Path


def _env(key: str, default: str) -> str:
    return os.environ.get(key, default)


@dataclass
class ServiceSettings:
    # ── WebSocket server ───────────────────────────────────────────────────────
    ws_host: str  = field(default_factory=lambda: _env("WS_HOST", "0.0.0.0"))
    ws_port: int  = field(default_factory=lambda: int(_env("WS_PORT", "8765")))

    # ── Template detection ─────────────────────────────────────────────────────
    template_dir: Path = field(
        default_factory=lambda: Path(_env("TEMPLATE_DIR", "/app/templates"))
    )
    detection_threshold: float = field(
        default_factory=lambda: float(_env("DETECTION_THRESHOLD", "0.80"))
    )
    # Resize templates to this fraction of the frame before matching (1.0 = no resize)
    template_scale: float = field(
        default_factory=lambda: float(_env("TEMPLATE_SCALE", "1.0"))
    )

    # ── State machine ──────────────────────────────────────────────────────────
    # Maximum seconds allowed in a single state before treating it as a hang.
    state_timeout_sec: float = field(
        default_factory=lambda: float(_env("STATE_TIMEOUT_SEC", "60.0"))
    )
    # Maximum consecutive frames processed in one state without a transition.
    max_state_iterations: int = field(
        default_factory=lambda: int(_env("MAX_STATE_ITERATIONS", "300"))
    )

    # ── Circuit breaker ────────────────────────────────────────────────────────
    circuit_breaker_threshold: int = field(
        default_factory=lambda: int(_env("CB_THRESHOLD", "10"))
    )
    circuit_breaker_cooldown: float = field(
        default_factory=lambda: float(_env("CB_COOLDOWN", "30.0"))
    )

    # ── Logging ────────────────────────────────────────────────────────────────
    log_level: str  = field(default_factory=lambda: _env("LOG_LEVEL",  "INFO"))
    log_json: bool  = field(default_factory=lambda: _env("LOG_JSON", "false").lower() == "true")


# Module-level singleton
settings = ServiceSettings()
