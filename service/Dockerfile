# ─────────────────────────────────────────────────────────────────────────────
# Multi-stage build — keeps the final image lean (~300 MB instead of ~800 MB)
# ─────────────────────────────────────────────────────────────────────────────

# ── Stage 1: dependency builder ───────────────────────────────────────────────
FROM python:3.12-slim AS builder

WORKDIR /build

# Install wheels into a prefix we can copy cleanly in the next stage
# Build context is the project root (see docker-compose.yml context: .)
# so all paths must be relative to the root, not to service/
COPY service/requirements.txt .
# Install deps, then force-reinstall headless cv2 to override the full
# opencv-python that rapidocr-onnxruntime pulls in as a transitive dep.
RUN pip install --no-cache-dir --prefix=/install -r requirements.txt \
 && pip install --no-cache-dir --prefix=/install --force-reinstall \
      "opencv-python-headless==4.10.*"


# ── Stage 2: runtime image ────────────────────────────────────────────────────
FROM python:3.12-slim

# opencv-python-headless needs libgomp (OpenMP) and libglib2.0
RUN apt-get update \
 && apt-get install -y --no-install-recommends \
      libgomp1 \
      libglib2.0-0 \
 && rm -rf /var/lib/apt/lists/*

WORKDIR /app

# Copy installed packages from builder
COPY --from=builder /install /usr/local

# Copy application source
COPY shared/  ./shared/
COPY service/ ./

# Non-root user for security
RUN useradd --system --uid 1000 --no-create-home appuser \
 && chown -R appuser:appuser /app
USER appuser

# Runtime config via env vars (all have safe defaults in config/settings.py)
ENV PYTHONUNBUFFERED=1 \
    PYTHONDONTWRITEBYTECODE=1 \
    PYTHONPATH=/app

# Healthcheck: verify the Python environment is functional
HEALTHCHECK --interval=30s --timeout=5s --start-period=10s --retries=3 \
    CMD python -c "import cv2, websockets, numpy, fastapi, uvicorn; print('ok')"

EXPOSE 8765
# Monitoring dashboard
EXPOSE 8080

CMD ["python", "-m", "src.main"]
