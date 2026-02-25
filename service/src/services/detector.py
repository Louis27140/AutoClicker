"""
service/src/services/detector.py
---------------------------------
OpenCV template-matching detector.

Design principles
-----------------
• No fixed pixel coordinates — all matches are expressed as normalised
  bounding boxes relative to the frame dimensions.
• Templates are loaded from disk on first use and cached in memory.
• Hot-reload: call reload_templates() to pick up new template images
  without restarting the service.
• Threshold is configurable per-template (via filename convention) or
  falls back to the global threshold.

Template naming convention
--------------------------
    <template_name>[_t<threshold>].png
    e.g.  hub_icon.png          → uses global threshold
          confirm_button_t90.png → uses threshold 0.90

Extending to OCR (future)
--------------------------
Add a separate OcrDetector class:
    pip install easyocr            # GPU-capable, language-aware
    # or: pip install pytesseract  # Tesseract wrapper, lighter

    result = reader.readtext(frame_gray)
    detections["text:Accept"] = any("Accept" in r[1] for r in result)
"""

from __future__ import annotations

import json
import logging
import re
from dataclasses import dataclass
from pathlib import Path

import cv2
import numpy as np

log = logging.getLogger(__name__)

_THRESHOLD_RE = re.compile(r"_t(\d{2,3})$")   # suffix _t80 → 0.80, _t100 → 1.00
_THRESHOLDS_FILE = "thresholds.json"          # stored alongside the template PNGs


@dataclass(frozen=True)
class TemplateMatch:
    """A single detected template occurrence."""
    name:       str
    score:      float          # TM_CCOEFF_NORMED value [0.0–1.0]
    # Normalised bounding box [0.0–1.0] relative to the frame
    x:          float          # top-left
    y:          float
    w:          float
    h:          float

    @property
    def center_x(self) -> float:
        return self.x + self.w / 2

    @property
    def center_y(self) -> float:
        return self.y + self.h / 2


class TemplateDetector:
    """
    Loads PNG templates from a directory and matches them against frames
    using cv2.matchTemplate (TM_CCOEFF_NORMED).

    Thread-safety: NOT thread-safe — call from a single asyncio task.
    """

    def __init__(self, template_dir: Path, global_threshold: float = 0.80) -> None:
        self._dir       = template_dir
        self._threshold = global_threshold
        self._cache: dict[str, tuple[np.ndarray, float]] = {}   # name → (template_gray, threshold)
        self._overrides: dict[str, float] = {}                   # name → user-set threshold
        self._thresholds_path = self._dir / _THRESHOLDS_FILE
        self._load_overrides()
        self.reload_templates()

    # ── Public API ─────────────────────────────────────────────────────────────

    def list_templates(self) -> list[dict]:
        """Return per-template info: name, effective threshold, override flag, default."""
        out = []
        for name, (_, thr) in sorted(self._cache.items()):
            base = self._base_threshold(name)
            out.append({
                "name":     name,
                "threshold": thr,
                "override": name in self._overrides,
                "default":  base,
            })
        return out

    def get_thresholds(self) -> dict[str, float]:
        """Return only the user overrides dict."""
        return dict(self._overrides)

    def set_threshold(self, name: str, value: float | None) -> None:
        """Set or clear a per-template threshold override and persist to disk."""
        if value is None:
            self._overrides.pop(name, None)
        else:
            self._overrides[name] = float(value)
        # Rebuild effective threshold in cache
        if name in self._cache:
            img, _ = self._cache[name]
            self._cache[name] = (img, self._effective_threshold(name))
        self._save_overrides()

    def reload_templates(self) -> None:
        """Re-scan template directory and refresh cache."""
        self._load_overrides()
        self._cache.clear()
        if not self._dir.exists():
            log.warning("Template directory not found: %s", self._dir)
            return

        loaded = 0
        for path in sorted(self._dir.rglob("*.png")):
            img = cv2.imread(str(path), cv2.IMREAD_GRAYSCALE)
            if img is None:
                log.warning("Could not load template: %s", path)
                continue

            stem = path.stem
            name = _THRESHOLD_RE.sub("", stem)   # strip _t<nn> suffix
            self._cache[name] = (img, self._effective_threshold(name, stem))
            loaded += 1

        log.info("Loaded %d template(s) from %s", loaded, self._dir)

    def detect_all(self, frame_bgr: np.ndarray) -> dict[str, bool]:
        """
        Run all templates against the frame.

        Returns a dict mapping ``<name>_detected`` → bool, suitable for
        feeding directly into StateMachine.update().
        """
        gray    = cv2.cvtColor(frame_bgr, cv2.COLOR_BGR2GRAY)
        results: dict[str, bool] = {}

        for name, (template, threshold) in self._cache.items():
            match = self._match(gray, name, template, threshold)
            results[f"{name}_detected"] = match is not None

        return results

    def detect_with_locations(self, frame_bgr: np.ndarray) -> list[TemplateMatch]:
        """
        Run all templates and return full match objects (including position).
        Use when the action planner needs coordinates, not just presence.
        """
        gray    = cv2.cvtColor(frame_bgr, cv2.COLOR_BGR2GRAY)
        matches: list[TemplateMatch] = []

        fh, fw = gray.shape[:2]

        for name, (template, threshold) in self._cache.items():
            m = self._match(gray, name, template, threshold)
            if m is not None:
                th, tw = template.shape[:2]
                matches.append(TemplateMatch(
                    name    = name,
                    score   = float(m[2]),
                    x       = m[0] / fw,
                    y       = m[1] / fh,
                    w       = tw / fw,
                    h       = th / fh,
                ))

        return matches

    def detect_one(
        self,
        frame_bgr: np.ndarray,
        name: str,
        threshold: float | None = None,
        *,
        hint_x: float | None = None,
        hint_y: float | None = None,
        offset_x: float | None = None,
        offset_y: float | None = None,
        hint_radius_ratio: float = 0.18,
    ) -> TemplateMatch | None:
        """Detect a single named template. Returns None if not found."""
        if name not in self._cache:
            log.warning("Template '%s' not in cache", name)
            return None

        template, thr = self._cache[name]
        if threshold is not None:
            thr = threshold

        gray = cv2.cvtColor(frame_bgr, cv2.COLOR_BGR2GRAY)
        m = self._match_near(
            gray,
            name,
            template,
            thr,
            hint_x=hint_x,
            hint_y=hint_y,
            offset_x=offset_x,
            offset_y=offset_y,
            hint_radius_ratio=hint_radius_ratio,
        )
        if m is None:
            m = self._match(gray, name, template, thr)
        if m is None and name.startswith("teach_"):
            m = self._match_teach_runtime_variant_near(
                gray,
                name,
                template,
                thr,
                hint_x=hint_x,
                hint_y=hint_y,
                offset_x=offset_x,
                offset_y=offset_y,
                hint_radius_ratio=hint_radius_ratio,
            )
        if m is None and name.startswith("teach_"):
            m = self._match_teach_runtime_variant(gray, name, template, thr)
        if m is None:
            return None

        fh, fw    = gray.shape[:2]
        th, tw    = template.shape[:2]
        return TemplateMatch(
            name=name, score=float(m[2]),
            x=m[0]/fw, y=m[1]/fh,
            w=tw/fw,   h=th/fh,
        )

    # ── Internal ───────────────────────────────────────────────────────────────

    def _match(
        self,
        gray_frame: np.ndarray,
        name: str,
        template:   np.ndarray,
        threshold:  float,
    ) -> tuple[int, int, float] | None:
        """
        Returns (top_left_x, top_left_y, score) or None.

        Guard: if the template is larger than the frame in either dimension,
        skip rather than crash.
        """
        fh, fw = gray_frame.shape[:2]
        th, tw = template.shape[:2]

        if tw > fw or th > fh:
            log.debug("Template '%s' (%dx%d) larger than frame (%dx%d) — skip", name, tw, th, fw, fh)
            return None

        result = cv2.matchTemplate(gray_frame, template, cv2.TM_CCOEFF_NORMED)
        _, max_val, _, max_loc = cv2.minMaxLoc(result)

        if max_val >= threshold:
            log.debug("Detected '%s' score=%.3f at %s", name, max_val, max_loc)
            return (max_loc[0], max_loc[1], max_val)

        # Log near-misses at INFO so the user can tune the threshold or the template.
        if max_val >= threshold * 0.7:
            log.info(
                "Near-miss '%s': score=%.3f < threshold=%.2f  "
                "(rename to %s_t%d.png to lower the threshold)",
                name, max_val, threshold,
                name, int(max_val * 100),
            )
        return None

    def _match_near(
        self,
        gray_frame: np.ndarray,
        name: str,
        template: np.ndarray,
        threshold: float,
        *,
        hint_x: float | None,
        hint_y: float | None,
        offset_x: float | None,
        offset_y: float | None,
        hint_radius_ratio: float,
    ) -> tuple[int, int, float] | None:
        """
        Local-first match around the recorded click position.

        This reduces false positives when the same button/text appears multiple
        times on screen. If the local search fails, caller can fallback global.
        """
        if hint_x is None or hint_y is None:
            return None

        fh, fw = gray_frame.shape[:2]
        th, tw = template.shape[:2]
        if tw > fw or th > fh:
            return None

        hx = int(round(_clamp01(hint_x) * max(fw - 1, 1)))
        hy = int(round(_clamp01(hint_y) * max(fh - 1, 1)))
        ox = _clamp01(0.5 if offset_x is None else offset_x)
        oy = _clamp01(0.5 if offset_y is None else offset_y)

        expected_x = int(round(hx - ox * tw))
        expected_y = int(round(hy - oy * th))
        margin = max(24, int(round(min(fw, fh) * max(0.04, hint_radius_ratio))))

        x1 = max(0, expected_x - margin)
        y1 = max(0, expected_y - margin)
        x2 = min(fw, expected_x + tw + margin)
        y2 = min(fh, expected_y + th + margin)

        if x2 - x1 < tw or y2 - y1 < th:
            return None

        roi = gray_frame[y1:y2, x1:x2]
        m = self._match(roi, f"{name}@near", template, threshold)
        if m is not None:
            return (x1 + m[0], y1 + m[1], m[2])
        return None

    def _match_teach_runtime_variant(
        self,
        gray_frame: np.ndarray,
        name: str,
        template: np.ndarray,
        threshold: float,
    ) -> tuple[int, int, float] | None:
        """
        Runtime fallback for auto-generated click templates.

        Many teach templates accidentally include the mouse cursor / hover glow.
        For wide menu buttons (e.g. "Rest"), the left text region is often much
        more stable than the full hovered crop. We derive a couple of anchored
        sub-templates on the fly and, if they match, reuse the same top-left.
        """
        th, tw = template.shape[:2]
        if tw < 48 or th < 16:
            return None

        # Slightly more permissive than the main threshold because these crops
        # are smaller and can vary more frame-to-frame.
        variant_thr = max(0.58, threshold - 0.10)

        variants: list[tuple[str, np.ndarray]] = []

        # Left slice: tends to keep the label text while excluding the cursor.
        left_w = max(24, min(tw, int(tw * 0.45)))
        if left_w < tw:
            variants.append(("left", template[:, :left_w]))

        # Top-left slice: often excludes hover cursor that sits lower/center.
        tl_w = max(24, min(tw, int(tw * 0.55)))
        tl_h = max(16, min(th, int(th * 0.70)))
        if tl_w < tw or tl_h < th:
            variants.append(("top_left", template[:tl_h, :tl_w]))

        for tag, sub in variants:
            m = self._match(gray_frame, f"{name}@{tag}", sub, variant_thr)
            if m is not None:
                log.info(
                    "Teach runtime fallback matched '%s' via %s crop (score=%.3f, thr=%.2f)",
                    name, tag, m[2], variant_thr,
                )
                return m

        return None

    def _match_teach_runtime_variant_near(
        self,
        gray_frame: np.ndarray,
        name: str,
        template: np.ndarray,
        threshold: float,
        *,
        hint_x: float | None,
        hint_y: float | None,
        offset_x: float | None,
        offset_y: float | None,
        hint_radius_ratio: float,
    ) -> tuple[int, int, float] | None:
        if hint_x is None or hint_y is None:
            return None

        fh, fw = gray_frame.shape[:2]
        th, tw = template.shape[:2]
        if tw > fw or th > fh:
            return None

        hx = int(round(_clamp01(hint_x) * max(fw - 1, 1)))
        hy = int(round(_clamp01(hint_y) * max(fh - 1, 1)))
        ox = _clamp01(0.5 if offset_x is None else offset_x)
        oy = _clamp01(0.5 if offset_y is None else offset_y)

        expected_x = int(round(hx - ox * tw))
        expected_y = int(round(hy - oy * th))
        margin = max(24, int(round(min(fw, fh) * max(0.04, hint_radius_ratio))))

        x1 = max(0, expected_x - margin)
        y1 = max(0, expected_y - margin)
        x2 = min(fw, expected_x + tw + margin)
        y2 = min(fh, expected_y + th + margin)

        if x2 - x1 < 8 or y2 - y1 < 8:
            return None

        roi = gray_frame[y1:y2, x1:x2]
        m = self._match_teach_runtime_variant(roi, f"{name}@near", template, threshold)
        if m is not None:
            return (x1 + m[0], y1 + m[1], m[2])
        return None

    def _load_overrides(self) -> None:
        try:
            raw = json.loads(self._thresholds_path.read_text(encoding="utf-8"))
            self._overrides = {k: float(v) for k, v in raw.items() if isinstance(v, (int, float))}
        except FileNotFoundError:
            pass
        except Exception as exc:
            log.warning("Could not load thresholds.json: %s", exc)

    def _save_overrides(self) -> None:
        try:
            self._thresholds_path.parent.mkdir(parents=True, exist_ok=True)
            self._thresholds_path.write_text(
                json.dumps(self._overrides, indent=2, sort_keys=True, ensure_ascii=False) + "\n",
                encoding="utf-8",
            )
        except Exception as exc:
            log.error("Could not save thresholds.json: %s", exc)

    def _base_threshold(self, name: str, stem: str | None = None) -> float:
        """Threshold from filename convention and global default (no override)."""
        s = stem if stem is not None else name
        m = _THRESHOLD_RE.search(s)
        if m:
            return int(m.group(1)) / 100.0
        if name.startswith("teach_"):
            return min(self._threshold, 0.72)
        return self._threshold

    def _effective_threshold(self, name: str, stem: str | None = None) -> float:
        """Override takes priority; fallback to filename/global convention."""
        if name in self._overrides:
            return self._overrides[name]
        return self._base_threshold(name, stem)

    def _parse_threshold(self, stem: str) -> float:
        """Legacy helper — prefer _effective_threshold for new call sites."""
        name = _THRESHOLD_RE.sub("", stem)
        return self._effective_threshold(name, stem)


def _clamp01(v: float) -> float:
    x = float(v)
    if x < 0.0:
        return 0.0
    if x > 1.0:
        return 1.0
    return x
