"""End-to-end verification tests for converter_worker.py."""

import json
import subprocess
import sys
import tempfile
from pathlib import Path

from PIL import Image, ImageDraw

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT))

import converter_worker as cw  # noqa: E402


def make_test_image(path: Path) -> None:
    im = Image.new("RGBA", (320, 220), (255, 110, 50, 255))
    draw = ImageDraw.Draw(im)
    draw.ellipse((40, 30, 280, 190), fill=(255, 250, 240, 220))
    im.save(path, format="PNG")


def test_image_conversions(tmp: Path) -> None:
    src = tmp / "sample.png"
    make_test_image(src)

    info = cw.inspect_file(str(src))
    assert info["supported"] is True
    assert info["source_ext"] == "PNG"
    assert len(info["targets"]) == 8
    assert "PNG" not in info["targets"]

    for target in ["JPG", "WEBP", "HEIC", "GIF", "AVIF", "BMP", "TIFF", "ICO", "PDF", "DOCX"]:
        res = cw.convert_single_file(str(src), target)
        assert res["ok"], f"Image -> {target} failed: {res}"
        out = Path(res["output_path"])
        assert out.is_file() and out.stat().st_size > 100, f"Empty output for {target}"

    # Verify HEIC -> PNG round-trip
    heic_src = tmp / "sample.heic"
    roundtrip = cw.convert_single_file(str(heic_src), "PNG", str(tmp / "rt"))
    assert roundtrip["ok"], f"HEIC -> PNG failed: {roundtrip}"
    assert Path(roundtrip["output_path"]).is_file()


def test_document_and_pdf_conversions(tmp: Path) -> None:
    md_src = tmp / "notes.md"
    md_src.write_text("# Quarterly Report\n\nHello **ShiftConvert**!\n\n- Item A\n- Item B\n", encoding="utf-8")

    for target in ["DOCX", "HTML", "TXT", "PDF", "RTF", "JSON"]:
        res = cw.convert_single_file(str(md_src), target)
        assert res["ok"], f"MD -> {target} failed: {res}"
        assert Path(res["output_path"]).is_file() and Path(res["output_path"]).stat().st_size > 0

    pdf_src = tmp / "notes.pdf"
    for target in ["PNG", "JPG", "TXT", "MD", "HTML", "DOCX"]:
        res = cw.convert_single_file(str(pdf_src), target, str(tmp / "pdf_out"))
        assert res["ok"], f"PDF -> {target} failed: {res}"
        assert Path(res["output_path"]).exists()

    docx_src = tmp / "notes.docx"
    for target in ["TXT", "MD", "HTML", "PDF", "PNG"]:
        res = cw.convert_single_file(str(docx_src), target, str(tmp / "docx_out"))
        assert res["ok"], f"DOCX -> {target} failed: {res}"
        assert Path(res["output_path"]).exists()


def test_structured_data_conversions(tmp: Path) -> None:
    csv_src = tmp / "users.csv"
    csv_src.write_text("name,role\nAlice,Admin\nBob,User\n", encoding="utf-8")

    for target in ["JSON", "YAML", "XML", "HTML", "MD", "PDF", "DOCX"]:
        res = cw.convert_single_file(str(csv_src), target)
        assert res["ok"], f"CSV -> {target} failed: {res}"
        assert Path(res["output_path"]).is_file()

    json_src = tmp / "users.json"
    res = cw.convert_single_file(str(json_src), "CSV", str(tmp / "from_json"))
    assert res["ok"], f"JSON -> CSV failed: {res}"


def test_media_conversions(tmp: Path) -> None:
    ffmpeg = cw.find_ffmpeg()
    mp4_src = tmp / "clip.mp4"
    subprocess.run(
        [
            ffmpeg, "-y", "-hide_banner", "-loglevel", "error",
            "-f", "lavfi", "-i", "color=c=orange:s=320x240:d=1",
            "-f", "lavfi", "-i", "sine=frequency=440:duration=1",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", "-shortest", str(mp4_src),
        ],
        check=True,
    )

    for target in ["MOV", "WEBM", "GIF", "MP3", "WAV", "JPG"]:
        res = cw.convert_single_file(str(mp4_src), target)
        assert res["ok"], f"MP4 -> {target} failed: {res}"
        assert Path(res["output_path"]).is_file() and Path(res["output_path"]).stat().st_size > 100

    mp3_src = tmp / "clip.mp3"
    for target in ["WAV", "FLAC", "OGG", "OPUS", "MP4"]:
        res = cw.convert_single_file(str(mp3_src), target, str(tmp / "audio_out"))
        assert res["ok"], f"MP3 -> {target} failed: {res}"
        assert Path(res["output_path"]).is_file() and Path(res["output_path"]).stat().st_size > 100


def test_stdio_worker_protocol(tmp: Path) -> None:
    src = tmp / "stdio_test.png"
    make_test_image(src)
    venv_py = ROOT / ".venv" / "Scripts" / "python.exe"
    proc = subprocess.Popen(
        [str(venv_py), str(ROOT / "converter_worker.py")],
        stdin=subprocess.PIPE,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
        encoding="utf-8",
    )
    try:
        reqs = [
            {"id": "1", "action": "ping"},
            {"id": "2", "action": "inspect", "path": str(src)},
            {"id": "3", "action": "convert", "path": str(src), "target": "WEBP"},
        ]
        for r in reqs:
            proc.stdin.write(json.dumps(r) + "\n")
        proc.stdin.flush()
        proc.stdin.close()
        lines = [json.loads(line) for line in proc.stdout.read().splitlines() if line.strip()]
        assert len(lines) == 3
        assert lines[0]["ok"] and lines[0]["pong"]
        assert lines[1]["ok"] and lines[1]["supported"] and len(lines[1]["targets"]) == 8
        assert lines[2]["ok"] and Path(lines[2]["output_path"]).is_file()
    finally:
        proc.wait(timeout=10)


def main() -> None:
    with tempfile.TemporaryDirectory() as td:
        tmp = Path(td)
        test_image_conversions(tmp)
        print("PASS: image conversions (PNG/JPG/WEBP/HEIC/GIF/AVIF/BMP/TIFF/ICO/PDF/DOCX + HEIC roundtrip)")
        test_document_and_pdf_conversions(tmp)
        print("PASS: document & PDF conversions (MD/DOCX/PDF/HTML/TXT/RTF/JSON/PNG)")
        test_structured_data_conversions(tmp)
        print("PASS: structured data conversions (CSV/JSON/YAML/XML/PDF/DOCX)")
        test_media_conversions(tmp)
        print("PASS: video & audio conversions (MP4/MOV/WEBM/GIF/MP3/WAV/FLAC/OGG/OPUS/JPG)")
        test_stdio_worker_protocol(tmp)
        print("PASS: stdio JSON-RPC worker protocol")


if __name__ == "__main__":
    main()
