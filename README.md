# VoiceOnly

![Platform](https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0078D6)
![.NET](https://img.shields.io/badge/.NET-10.0-512BD4)
![ONNX Runtime](https://img.shields.io/badge/Inference-DirectML%20%2B%20CPU-76B900)
![License](https://img.shields.io/badge/License-MIT-2ea44f)

**VoiceOnly** is a single-executable system-wide real-time speech isolator for Windows. It suppresses background music across any media player or browser (VLC, Chrome, Firefox, MPV, or any desktop player) while passing spoken human narration cleanly to your speakers or headphones.

## Features

- **System-Wide Audio Filtering:** Works across all playback applications on Windows without installing kernel drivers or virtual audio devices.
- **48 kHz Streaming Speech Isolation:** Combines stereo Mid/Side music pre-suppression with a 48 kHz streaming neural speech model embedded directly inside the single executable.
- **Hardware-Accelerated Inference:** Automatically runs on NVIDIA GPUs via DirectML with seamless CPU fallback, displaying live process CPU and GPU usage.
- **Zero Impact When Closed:** Uses a heartbeat-guarded shared-memory bridge with the Windows audio graph; stopping the filter or closing the application immediately restores untouched hardware pass-through.
- **Simple Single-Button Interface:** Includes a configurable **Auto Start** toggle, live CPU/GPU/status telemetry, concise milestone log view, and Turkish/English localization (`UserData/lang.tr.xml`, `UserData/lang.en.xml`).

## Installation

Download the desired single-file executable from the [Releases](../../releases) page:

- **`VoiceOnly.exe`** — Self-contained single executable (no .NET installation required).
- **`VoiceOnly-FrameworkDependent-RequiresNET10.exe`** — Compact single executable requiring the **.NET 10.0 Windows Desktop Runtime (x64)**.

Place the executable in its own folder (for example `VoiceOnly\VoiceOnly.exe`) and launch it. Portable settings and language files are stored automatically under `UserData\`, and diagnostic logs are written under `AppCache\Logs\`. On first launch, Windows asks once for administrator permission to register the user-mode audio processor on the active playback endpoint.

> The executables are digitally signed. To let Windows verify the signature, run `Install-Certificate.cmd` from `SignatureTrust.zip` once. The programs run without it; only the signature stays unverified.
