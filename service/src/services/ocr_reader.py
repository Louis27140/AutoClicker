"""
service/src/services/ocr_reader.py
------------------------------------
Thin wrapper around RapidOCR for reading numeric values from game frames.

Design notes
------------
• Lazy-initialised: the ONNX engine is loaded on first use, not at import time.
• If rapidocr-onnxruntime is not installed the reader logs a warning and returns
  None for every read — the rest of the system degrades gracefully.
• Preprocessing pipeline: crop → upscale (min 48px tall) → CLAHE contrast
  enhancement → grayscale.  This improves digit legibility on dark game UIs.
• Returns the first integer or decimal number found in the OCR result.
  Comma/space thousands separators are stripped (e.g. "1,234" → 1234.0).
"""

from __future__ import annotations

import logging
import re

import cv2
import numpy as np

log = logging.getLogger(__name__)

_NUMBER_RE = re.compile(r"\d[\d,. ]*")   # matches "1,234" or "42.5" etc.

_MIN_ROI_PX = 48   # upscale so the shorter dimension is at least this many px


class OcrReader:
    """
    Reads numeric values from a normalised region of a BGR frame.

    Thread-safety: NOT thread-safe — call from a single asyncio task.
    """

    def __init__(self) -> None:
        self._engine = None   # None = uninitialised, False = failed to load

    # ── Public API ─────────────────────────────────────────────────────────────

    def read_number(
        self,
        frame_bgr: np.ndarray,
        rx: float,
        ry: float,
        rw: float,
        rh: float,
    ) -> float | None:
        """
        Crop the normalised rectangle from *frame_bgr* and return the first
        number found by OCR, or None if no number could be read.

        Parameters
        ----------
        rx, ry : float   Top-left corner of the region, normalised [0–1].
        rw, rh : float   Width / height of the region, normalised [0–1].
        """
        self._ensure_engine()
        if not self._engine:
            return None

        roi = self._crop(frame_bgr, rx, ry, rw, rh)
        if roi is None:
            return None

        roi = self._preprocess(roi)

        try:
            result, _ = self._engine(roi)
        except Exception as exc:
            log.warning("OCR engine error: %s", exc)
            return None

        if not result:
            return None

        for line in result:
            # RapidOCR returns list of [bbox, text, confidence]
            text = line[1] if isinstance(line, (list, tuple)) and len(line) > 1 else str(line)
            m = _NUMBER_RE.search(str(text))
            if m:
                raw = m.group().replace(",", "").replace(" ", "")
                try:
                    return float(raw)
                except ValueError:
                    continue

        return None

    # ── Internal ───────────────────────────────────────────────────────────────

    def _ensure_engine(self) -> None:
        if self._engine is not None:
            return
        try:
            from rapidocr_onnxruntime import RapidOCR  # type: ignore[import]
            self._engine = RapidOCR()
            log.info("RapidOCR engine initialised")
        except ImportError:
            log.warning(
                "rapidocr-onnxruntime not installed — OCR actions will be skipped. "
                "Run: pip install rapidocr-onnxruntime"
            )
            self._engine = False
        except Exception as exc:
            log.error("Failed to initialise RapidOCR: %s", exc)
            self._engine = False

    def _crop(
        self,
        frame_bgr: np.ndarray,
        rx: float, ry: float,
        rw: float, rh: float,
    ) -> np.ndarray | None:
        fh, fw = frame_bgr.shape[:2]
        x1 = max(0, int(rx * fw))
        y1 = max(0, int(ry * fh))
        x2 = min(fw, int((rx + rw) * fw))
        y2 = min(fh, int((ry + rh) * fh))
        if x2 <= x1 or y2 <= y1:
            log.debug("OCR crop is empty: rx=%.3f ry=%.3f rw=%.3f rh=%.3f", rx, ry, rw, rh)
            return None
        return frame_bgr[y1:y2, x1:x2]

    @staticmethod
    def _preprocess(roi: np.ndarray) -> np.ndarray:
        h, w = roi.shape[:2]
        # Upscale if too small — tiny text OCRs poorly
        scale = max(1.0, _MIN_ROI_PX / max(h, 1))
        if scale > 1.0:
            roi = cv2.resize(
                roi,
                (int(w * scale), int(h * scale)),
                interpolation=cv2.INTER_CUBIC,
            )
        # CLAHE on L channel for contrast boost (helps on dark HUD backgrounds)
        lab = cv2.cvtColor(roi, cv2.COLOR_BGR2LAB)
        l_ch, a_ch, b_ch = cv2.split(lab)
        clahe = cv2.createCLAHE(clipLimit=2.0, tileGridSize=(4, 4))
        lab = cv2.merge([clahe.apply(l_ch), a_ch, b_ch])
        return cv2.cvtColor(lab, cv2.COLOR_LAB2BGR)
