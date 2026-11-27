# Quick Hover File Converter (ShiftConvert)

A Windows 11 desktop utility that opens a frosted-glass radial conversion wheel at your cursor whenever you **hover over or drag a file and tap Left Shift**.

![ShiftConvert Radial Menu Preview](assets/preview.png)

## Features

- **Hover + Left Shift:** Point at a file on the **Desktop**, **File Explorer** (including Windows 11 multi-tab Explorer), **Open/Save dialogs**, or **Everything**, then:
  - **Tap Left Shift** to pin the radial wheel open and click your target format.
  - **Hold Left Shift**, hover a format slice, and **release Left Shift** to convert immediately.
- **Drag + Left Shift:** Drag a file from Explorer, Desktop, or another app, tap **Left Shift**, and drop it directly onto any format slice.
- **Native Windows 11 Frosted Glass UI:** Per-pixel transparent WPF overlay with live blurred desktop patch capture, rounded annular glass petals, and context-aware 8-format rings.
- **Supported Formats:**
  - **Images:** `PNG`, `JPG`, `WEBP`, `HEIC`, `GIF`, `AVIF`, `BMP`, `TIFF`, `ICO`, `TGA`, `SVG` (input), plus image → `PDF` / `DOCX`
  - **Documents & PDF:** `PDF` ↔ `DOCX`, `HTML`, `MD`, `TXT`, `RTF`, `PNG`, `JPG`, `WEBP`, `TIFF`, `JSON`
  - **Structured Data:** `CSV`, `JSON`, `YAML`, `XML` (plus → `HTML`, `MD`, `TXT`, `PDF`, `DOCX`)
  - **Video & Audio (via `ffmpeg`):** `MP4`, `MOV`, `WEBM`, `MKV`, `AVI`, `GIF`, `MP3`, `WAV`, `FLAC`, `AAC`, `M4A`, `OGG`, `OPUS`, `WMA`, thumbnail extraction (`JPG`), and audio-to-waveform video (`MP4` / `WEBM`)
- **System Tray Companion:** Runs quietly in the tray with options to save in a `Converted/` subfolder, auto-reveal outputs in File Explorer, view conversion history, or start with Windows.

## Requirements

- Windows 10 / 11 (x64, .NET Framework 4.8 built in)
- Python 3.11+
- [`ffmpeg`](https://ffmpeg.org/) on `PATH` (for video/audio conversions)

## Quick Setup & Build

```powershell
# 1. Create virtual environment and install Python dependencies
python -m venv .venv
.\.venv\Scripts\pip.exe install -r requirements.txt

# 2. Build ShiftConvert.exe using .NET Framework csc.exe
.\build.bat

# 3. Launch
.\Launch ShiftConvert.bat
```

## Tests

```powershell
.\.venv\Scripts\python.exe tests\test_conversions.py
```
