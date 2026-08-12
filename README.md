# AutoMHWilds

Automation agent for **Monster Hunter Wilds** — screen capture, template/OCR detection, and input playback in a single Windows WPF application. No external service or Python runtime required.

## Architecture

Everything runs in-process inside `agent/` (`AutoClicker.Agent`, .NET 9, WPF):

| Folder | Responsibility |
|---|---|
| `Capture/` | Screen capture — DXGI Desktop Duplication (`DxCapture.cs`) with a GDI fallback (`WindowCapture.cs`), window targeting (`ForegroundWindowGuard.cs`) |
| `Detection/` | OpenCV template matching (`TemplateDetector.cs`, via OpenCvSharp) and OCR (`OcrDetector.cs`) |
| `Flows/` | Recording (`FlowRecorder.cs`), sequential replay (`FlowRunner.cs`) and multi-flow orchestration (`Pipeline*.cs`) |
| `Input/` | Low-level mouse/keyboard injection (`Win32Input.cs`), input capture during teaching (`InputPollingRecorder.cs`), virtual Xbox controller (`XInputGamepad.cs`, via ViGEm) |
| `UI/` | WPF windows — main control panel (`AgentWindow`), template capture and OCR region pickers, system tray (`TrayManager.cs`) |
| `config/` | `AgentSettings.cs` — all runtime settings, loaded from environment variables / `.env` |
| `Protocol/` | Shared data types (e.g. `UserInputEvent`) used internally between recorder and UI |

Detection templates live in `templates/`; recorded automation sequences live in `recordings/flows/*.json` (see `Flows/FlowModel.cs` for the schema — `click`, `click_match`, `wait_for_match`, `break_if_match`, OCR-based steps, gamepad actions, etc.).

> This design replaced an earlier two-process architecture (C# agent + separate Python OpenCV/OCR service over WebSocket). See [`docs/legacy-python-service.md`](docs/legacy-python-service.md) for that history.

## Requirements

- Windows 10 22H2+ (DXGI Desktop Duplication + per-monitor DPI APIs)
- [.NET 9 SDK](https://dotnet.microsoft.com/download)
- Optional: [ViGEm Bus Driver](https://github.com/ViGEm/ViGEmBus) if you want virtual gamepad output

## Setup

1. Copy `.env.example` to `agent/.env` and adjust (`TARGET_WINDOW_TITLE`, capture FPS, kill switch key, etc.)
2. Open `AutoMHWilds.sln` or build from the CLI:
   ```
   dotnet build AutoMHWilds.sln
   ```
3. Run `agent/AutoClicker.Agent.csproj` (or the built executable). The agent loads `.env` next to the `.exe` at startup.

## Usage

- Pick a target window/monitor and start capture from the main window.
- **Teach mode** records mouse/keyboard/gamepad input into a flow; template and OCR regions can be captured live from the current frame.
- **Flows** replay recorded sequences, with template/OCR matching used for wait/branch/verification steps.
- **Pipelines** chain multiple flows together.
- A configurable kill switch (default `F12`) stops any running automation immediately.

## Key dependencies

- `Vortice.Direct3D11` — DXGI/D3D11 bindings for screen capture
- `OpenCvSharp4` (+ `.runtime.win`) — in-process template matching
- `Nefarius.ViGEm.Client` — optional virtual Xbox controller
- `System.Drawing.Common` — image encoding
