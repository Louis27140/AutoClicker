# Legacy architecture: Python detection service (archived)

> **Status: historical reference only.** This describes the project as it existed before the
> `Remove legacy Python service, rework capture/input, rename agent to AutoClicker.Agent` commit,
> which merged all detection/automation logic into the C# agent using OpenCvSharp. Nothing here
> reflects the current codebase — see the root [`README.md`](../README.md) for that. The full
> source is still browsable in git history at the commit right before that change (`agent/MHWilds.Agent.csproj`
> was the project name at the time).

## Why it existed

The original design split responsibilities across two processes:

- **`agent/` (C#, `MHWilds.Agent`)** — thin capture/input client. Captured the screen (DXGI/GDI),
  streamed JPEG frames to the service, executed action commands it received back (mouse/keyboard),
  and could switch into a "teach mode" that captured manual input instead of executing commands.
- **`service/` (Python)** — did all the "thinking": OpenCV template matching, OCR, the flow/pipeline
  state machine, and a monitoring web dashboard. Chosen because OpenCV's Python ecosystem (and
  `rapidocr-onnxruntime` for OCR) was faster to prototype detection logic in than doing the same
  in C# at the time.

This was later replaced by a single-process C# agent (via `OpenCvSharp4`) once the detection logic
had stabilized — removing the WebSocket hop, the Docker dependency, and the two-runtime deployment
story.

## Wire protocol

Defined in `shared/protocol.py`, shared conceptually between both sides:

- **Agent → Service**: binary frames — `[4 bytes: JSON header length][JSON header][raw JPEG bytes]`
  (message type `frame`).
- **Service → Agent**: plain JSON text frames — `action` (execute a click/key/etc.), `status`,
  `teach_mode` (toggle input capture), `ack`, `error`. The agent sent `user_input` frames back
  during teach mode.
- Transport: a `websockets` server (`service/src/transport/ws_server.py`) on port `8765`.

## Service layout (`service/`)

| Path | Responsibility |
|---|---|
| `src/core/state_machine.py` | Top-level automation state machine |
| `src/core/flow_runner.py`, `pipeline_runner.py` | Flow/pipeline replay logic (Python-side equivalent of today's `Flows/FlowRunner.cs`) |
| `src/core/circuit_breaker.py` | Failure-threshold safety cutoff |
| `src/core/shared_state.py` | Cross-component shared state |
| `src/services/detector.py` | OpenCV template matching |
| `src/services/ocr_reader.py` | OCR via `rapidocr-onnxruntime` |
| `src/services/action_planner.py` | Decided which action to send the agent next |
| `src/recording/recorder.py`, `teacher.py`, `flow_author.py` | Teach-mode recording → flow JSON authoring |
| `src/transport/ws_server.py` | WebSocket server talking to the C# agent |
| `src/ui/server.py` + `src/ui/static/index.html` | FastAPI monitoring dashboard (port `8080`) |
| `config/settings.py`, `states_loader.py` | Env-based settings, `states.json` loader |
| `templates/`, `states.json`, `recordings/` | Same role as today's `templates/` and `recordings/flows/*.json` |

## Dependencies (`service/requirements.txt`)

`opencv-python-headless`, `websockets`, `numpy`, `fastapi` + `uvicorn` (dashboard), `rapidocr-onnxruntime` (OCR).

## Deployment (`docker-compose.yml`)

The service ran in Docker, exposing `8765` (WebSocket, consumed by the local C# agent) and `8080`
(dashboard), with `states.json`, `templates/`, `logs/`, and `recordings/` mounted as host volumes
so teach-mode output persisted across container restarts.
