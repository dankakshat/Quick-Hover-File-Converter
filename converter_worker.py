"""Persistent file-conversion worker for ShiftConvert.

Reads JSON-line requests from stdin and writes JSON-line responses to stdout.
Also supports CLI invocation:
    python converter_worker.py --inspect <path>
    python converter_worker.py --convert <path> <target_ext> [--out-dir <dir>]
"""

from __future__ import annotations

import argparse
import csv
import html as html_lib
import io
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import uuid
import xml.etree.ElementTree as ET
import zipfile
from pathlib import Path
from typing import Any

import pillow_heif
import pymupdf
import yaml
from PIL import Image, ImageOps

pillow_heif.register_heif_opener()
Image.init()

CREATE_NO_WINDOW = 0x08000000 if os.name == "nt" else 0

IMAGE_EXTS = {
    "png", "jpg", "jpeg", "webp", "heic", "heif", "gif",
    "avif", "bmp", "tiff", "tif", "ico", "tga", "svg",
}
VIDEO_EXTS = {"mp4", "mov", "mkv", "avi", "webm", "flv", "wmv", "m4v", "ts", "3gp"}
AUDIO_EXTS = {"mp3", "wav", "flac", "aac", "m4a", "ogg", "opus", "wma"}
DOC_EXTS = {"pdf", "docx", "doc", "rtf", "md", "markdown", "html", "htm", "txt", "log"}
DATA_EXTS = {"csv", "tsv", "json", "yaml", "yml", "xml"}
CODE_TEXT_EXTS = {
    "py", "js", "ts", "jsx", "tsx", "css", "scss", "sql", "ini",
    "cfg", "conf", "toml", "sh", "ps1", "bat", "c", "cpp", "h", "cs", "java", "rs", "go",
}
SKIP_EXTS = {"exe", "dll", "sys", "msi", "cab", "iso", "bin", "dat", "lnk", "url", "tmp"}

CANONICAL_EXT_ALIASES = {
    "jpeg": "JPG",
    "tif": "TIFF",
    "heif": "HEIC",
    "markdown": "MD",
    "htm": "HTML",
    "yml": "YAML",
}


def canonical_label(ext: str) -> str:
    clean = ext.lower().lstrip(".")
    return CANONICAL_EXT_ALIASES.get(clean, clean.upper())


def find_ffmpeg() -> str:
    found = shutil.which("ffmpeg")
    if found:
        return found
    for candidate in (
        r"C:\ProgramData\chocolatey\bin\ffmpeg.exe",
        r"C:\ffmpeg\bin\ffmpeg.exe",
    ):
        if os.path.isfile(candidate):
            return candidate
    raise RuntimeError("ffmpeg was not found on PATH.")


def find_browser_exe() -> str | None:
    for candidate in (
        r"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
        r"C:\Program Files\Microsoft\Edge\Application\msedge.exe",
        r"C:\Program Files\Google\Chrome\Application\chrome.exe",
        r"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe",
    ):
        if os.path.isfile(candidate):
            return candidate
    return None


def unique_output_path(src_path: Path, target_ext: str, out_dir: Path | None = None) -> Path:
    folder = out_dir if out_dir else src_path.parent
    folder.mkdir(parents=True, exist_ok=True)
    ext = target_ext.lower().lstrip(".")
    candidate = folder / f"{src_path.stem}.{ext}"
    if not candidate.exists():
        return candidate
    idx = 1
    while True:
        numbered = folder / f"{src_path.stem} ({idx}).{ext}"
        if not numbered.exists():
            return numbered
        idx += 1


def unique_output_dir(src_path: Path, suffix: str, out_dir: Path | None = None) -> Path:
    parent = out_dir if out_dir else src_path.parent
    parent.mkdir(parents=True, exist_ok=True)
    candidate = parent / f"{src_path.stem}_{suffix}"
    if not candidate.exists():
        candidate.mkdir(parents=True, exist_ok=True)
        return candidate
    idx = 1
    while True:
        numbered = parent / f"{src_path.stem}_{suffix} ({idx})"
        if not numbered.exists():
            numbered.mkdir(parents=True, exist_ok=True)
            return numbered
        idx += 1


def is_animated_gif(path: Path) -> bool:
    try:
        with Image.open(path) as im:
            return getattr(im, "n_frames", 1) > 1
    except Exception:
        return False


def is_likely_text_file(path: Path) -> bool:
    try:
        if path.stat().st_size > 8 * 1024 * 1024:
            return False
        raw = path.read_bytes()[:4096]
        if b"\x00" in raw:
            return False
        raw.decode("utf-8")
        return True
    except Exception:
        return False


def pick_targets(source_label: str, candidates: list[str], extra_pool: list[str]) -> list[str]:
    result: list[str] = []
    for fmt in candidates + extra_pool:
        if fmt != source_label and fmt not in result:
            result.append(fmt)
        if len(result) == 8:
            break
    return result


def inspect_file(path_str: str) -> dict[str, Any]:
    path = Path(path_str)
    if not path.is_file():
        return {"supported": False, "reason": "not_a_file"}

    ext = path.suffix.lower().lstrip(".")
    if not ext or ext in SKIP_EXTS:
        return {"supported": False, "reason": "unsupported_ext"}

    src_label = canonical_label(ext)
    category = "other"
    targets: list[str] = []

    if ext == "gif" and is_animated_gif(path):
        category = "animation"
        targets = pick_targets(
            src_label,
            ["MP4", "WEBM", "WEBP", "MOV", "PNG", "JPG", "AVIF", "PDF"],
            ["MKV", "TIFF"],
        )
    elif ext == "svg":
        category = "image"
        targets = pick_targets(
            src_label,
            ["PNG", "JPG", "WEBP", "PDF", "TIFF", "BMP", "AVIF", "ICO"],
            ["GIF", "DOCX"],
        )
    elif ext in IMAGE_EXTS:
        category = "image"
        targets = pick_targets(
            src_label,
            ["PNG", "WEBP", "HEIC", "GIF", "AVIF", "BMP", "PDF", "DOCX"],
            ["JPG", "TIFF", "ICO"],
        )
    elif ext == "pdf":
        category = "document"
        targets = ["PNG", "JPG", "WEBP", "TIFF", "DOCX", "TXT", "MD", "HTML"]
    elif ext in ("docx", "doc"):
        category = "document"
        targets = ["PDF", "TXT", "MD", "HTML", "PNG", "JPG", "RTF", "JSON"]
    elif ext in ("md", "markdown"):
        category = "document"
        targets = ["PDF", "DOCX", "HTML", "TXT", "PNG", "JPG", "RTF", "JSON"]
    elif ext in ("html", "htm"):
        category = "document"
        targets = ["PDF", "DOCX", "MD", "TXT", "PNG", "JPG", "WEBP", "JSON"]
    elif ext in ("txt", "log", "rtf"):
        category = "document"
        targets = ["PDF", "DOCX", "HTML", "MD", "PNG", "JPG", "JSON", "CSV"]
    elif ext in DATA_EXTS:
        category = "data"
        targets = pick_targets(
            src_label,
            ["JSON", "YAML", "CSV", "XML", "HTML", "MD", "TXT", "PDF"],
            ["DOCX"],
        )
    elif ext in VIDEO_EXTS:
        category = "video"
        targets = pick_targets(
            src_label,
            ["MP4", "MOV", "WEBM", "MKV", "GIF", "MP3", "WAV", "JPG"],
            ["AVI", "M4A"],
        )
    elif ext in AUDIO_EXTS:
        category = "audio"
        targets = pick_targets(
            src_label,
            ["MP3", "WAV", "FLAC", "AAC", "M4A", "OGG", "OPUS", "MP4"],
            ["WEBM", "WMA"],
        )
    elif ext in CODE_TEXT_EXTS or is_likely_text_file(path):
        category = "text"
        targets = ["PDF", "HTML", "TXT", "MD", "DOCX", "PNG", "JPG", "JSON"]
    else:
        return {"supported": False, "reason": "unknown_binary"}

    return {
        "supported": True,
        "path": str(path),
        "name": path.name,
        "source_ext": src_label,
        "category": category,
        "targets": targets[:8],
    }


def flatten_alpha(im: Image.Image, bg=(255, 255, 255)) -> Image.Image:
    im = ImageOps.exif_transpose(im)
    if im.mode in ("RGBA", "LA") or (im.mode == "P" and "transparency" in im.info):
        rgba = im.convert("RGBA")
        canvas = Image.new("RGB", rgba.size, bg)
        canvas.paste(rgba, mask=rgba.split()[3])
        return canvas
    if im.mode != "RGB":
        return im.convert("RGB")
    return im


def load_image_any(src: Path) -> Image.Image:
    if src.suffix.lower() == ".svg":
        doc = pymupdf.open(str(src))
        try:
            page = doc[0]
            pix = page.get_pixmap(matrix=pymupdf.Matrix(2.0, 2.0), alpha=True)
            return Image.open(io.BytesIO(pix.tobytes("png"))).copy()
        finally:
            doc.close()
    with Image.open(src) as im:
        im.load()
        return ImageOps.exif_transpose(im).copy()


def save_image_target(im: Image.Image, dest: Path, target_fmt: str) -> None:
    fmt = target_fmt.upper()
    if fmt in ("JPG", "JPEG"):
        flatten_alpha(im).save(dest, format="JPEG", quality=92, optimize=True)
    elif fmt == "PNG":
        im.save(dest, format="PNG", optimize=True)
    elif fmt == "WEBP":
        im.save(dest, format="WEBP", quality=90, method=4)
    elif fmt == "AVIF":
        im.save(dest, format="AVIF", quality=82)
    elif fmt in ("HEIC", "HEIF"):
        heif_img = im if im.mode in ("RGB", "RGBA") else im.convert("RGBA")
        heif_img.save(dest, format="HEIF", quality=85)
    elif fmt == "BMP":
        flatten_alpha(im).save(dest, format="BMP")
    elif fmt in ("TIFF", "TIF"):
        im.save(dest, format="TIFF", compression="tiff_lzw")
    elif fmt == "GIF":
        rgba = im.convert("RGBA")
        rgba.save(dest, format="GIF")
    elif fmt == "ICO":
        rgba = im.convert("RGBA")
        sizes = [(16, 16), (24, 24), (32, 32), (48, 48), (64, 64), (128, 128), (256, 256)]
        rgba.save(dest, format="ICO", sizes=sizes)
    elif fmt == "TGA":
        im.save(dest, format="TGA")
    elif fmt == "PDF":
        flatten_alpha(im).save(dest, format="PDF", resolution=150.0)
    else:
        raise ValueError(f"Unsupported image target: {target_fmt}")


def build_docx_from_blocks(
    dest: Path,
    paragraphs: list[tuple[str, str]] | None = None,
    images: list[tuple[bytes, int, int, str]] | None = None,
) -> None:
    """Create a valid minimal OOXML .docx archive containing paragraphs and/or images."""
    paragraphs = paragraphs or []
    images = images or []

    w_ns = "http://schemas.openxmlformats.org/wordprocessingml/2006/main"
    r_ns = "http://schemas.openxmlformats.org/officeDocument/2006/relationships"
    wp_ns = "http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing"
    a_ns = "http://schemas.openxmlformats.org/drawingml/2006/main"
    pic_ns = "http://schemas.openxmlformats.org/drawingml/2006/picture"

    body_parts: list[str] = []
    rel_entries: list[str] = []
    ext_types: set[str] = set()

    for idx, (img_bytes, px_w, px_h, ext) in enumerate(images, start=1):
        rid = f"rIdImg{idx}"
        ext_types.add(ext.lower())
        rel_entries.append(
            f'<Relationship Id="{rid}" '
            f'Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/image" '
            f'Target="media/image{idx}.{ext.lower()}"/>'
        )
        max_emu_w = 5760000  # 6.3 inches
        max_emu_h = 8100000  # 8.85 inches
        emu_w = max(1, px_w) * 9525
        emu_h = max(1, px_h) * 9525
        scale = min(max_emu_w / emu_w, max_emu_h / emu_h, 1.0)
        cx = int(emu_w * scale)
        cy = int(emu_h * scale)
        body_parts.append(
            f'<w:p><w:r><w:drawing>'
            f'<wp:inline distT="0" distB="0" distL="0" distR="0">'
            f'<wp:extent cx="{cx}" cy="{cy}"/>'
            f'<wp:docPr id="{idx}" name="Image {idx}"/>'
            f'<a:graphic><a:graphicData uri="http://schemas.openxmlformats.org/drawingml/2006/picture">'
            f'<pic:pic><pic:nvPicPr><pic:cNvPr id="{idx}" name="image{idx}.{ext.lower()}"/><pic:cNvPicPr/></pic:nvPicPr>'
            f'<pic:blipFill><a:blip r:embed="{rid}"/><a:stretch><a:fillRect/></a:stretch></pic:blipFill>'
            f'<pic:spPr><a:xfrm><a:off x="0" y="0"/><a:ext cx="{cx}" cy="{cy}"/></a:xfrm>'
            f'<a:prstGeom prst="rect"><a:avLst/></a:prstGeom></pic:spPr></pic:pic>'
            f'</a:graphicData></a:graphic></wp:inline></w:drawing></w:r></w:p>'
        )

    for style, text in paragraphs:
        escaped = html_lib.escape(text, quote=False)
        p_pr = ""
        if style == "h1":
            p_pr = '<w:pPr><w:pStyle w:val="Heading1"/></w:pPr>'
            run_pr = '<w:rPr><w:b/><w:sz w:val="32"/></w:rPr>'
        elif style == "h2":
            p_pr = '<w:pPr><w:pStyle w:val="Heading2"/></w:pPr>'
            run_pr = '<w:rPr><w:b/><w:sz w:val="26"/></w:rPr>'
        elif style == "code":
            run_pr = '<w:rPr><w:rFonts w:ascii="Consolas" w:hAnsi="Consolas"/><w:sz w:val="20"/></w:rPr>'
        else:
            run_pr = '<w:rPr><w:sz w:val="22"/></w:rPr>'
        lines = escaped.split("\n")
        runs = '<w:br/>'.join(f'<w:t xml:space="preserve">{ln}</w:t>' for ln in lines)
        body_parts.append(f"<w:p>{p_pr}<w:r>{run_pr}{runs}</w:r></w:p>")

    if not body_parts:
        body_parts.append("<w:p><w:r><w:t></w:t></w:r></w:p>")

    document_xml = (
        '<?xml version="1.0" encoding="UTF-8" standalone="yes"?>'
        f'<w:document xmlns:w="{w_ns}" xmlns:r="{r_ns}" xmlns:wp="{wp_ns}" xmlns:a="{a_ns}" xmlns:pic="{pic_ns}">'
        f'<w:body>{"".join(body_parts)}<w:sectPr><w:pgSz w:w="12240" w:h="15840"/>'
        '<w:pgMar w:top="1080" w:right="1080" w:bottom="1080" w:left="1080"/></w:sectPr>'
        "</w:body></w:document>"
    )

    content_defaults = [
        '<Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>',
        '<Default Extension="xml" ContentType="application/xml"/>',
    ]
    if "png" in ext_types:
        content_defaults.append('<Default Extension="png" ContentType="image/png"/>')
    if "jpg" in ext_types or "jpeg" in ext_types:
        content_defaults.append('<Default Extension="jpg" ContentType="image/jpeg"/>')

    content_types_xml = (
        '<?xml version="1.0" encoding="UTF-8" standalone="yes"?>'
        '<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">'
        + "".join(content_defaults)
        + '<Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/>'
        "</Types>"
    )
    root_rels_xml = (
        '<?xml version="1.0" encoding="UTF-8" standalone="yes"?>'
        '<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">'
        '<Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/>'
        "</Relationships>"
    )
    doc_rels_xml = (
        '<?xml version="1.0" encoding="UTF-8" standalone="yes"?>'
        '<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">'
        + "".join(rel_entries)
        + "</Relationships>"
    )

    with zipfile.ZipFile(dest, "w", compression=zipfile.ZIP_DEFLATED) as zf:
        zf.writestr("[Content_Types].xml", content_types_xml)
        zf.writestr("_rels/.rels", root_rels_xml)
        zf.writestr("word/document.xml", document_xml)
        zf.writestr("word/_rels/document.xml.rels", doc_rels_xml)
        for idx, (img_bytes, _, _, ext) in enumerate(images, start=1):
            zf.writestr(f"word/media/image{idx}.{ext.lower()}", img_bytes)


def extract_docx_blocks(src: Path) -> list[tuple[str, str]]:
    blocks: list[tuple[str, str]] = []
    with zipfile.ZipFile(src, "r") as zf:
        xml_bytes = zf.read("word/document.xml")
    root = ET.fromstring(xml_bytes)
    w_ns = "{http://schemas.openxmlformats.org/wordprocessingml/2006/main}"
    for p in root.iter(f"{w_ns}p"):
        style = "p"
        p_style = p.find(f"{w_ns}pPr/{w_ns}pStyle")
        if p_style is not None:
            val = p_style.attrib.get(f"{w_ns}val", "").lower()
            if "heading1" in val or val == "title":
                style = "h1"
            elif "heading2" in val or "heading3" in val:
                style = "h2"
        texts: list[str] = []
        for elem in p.iter():
            if elem.tag == f"{w_ns}t" and elem.text:
                texts.append(elem.text)
            elif elem.tag == f"{w_ns}br":
                texts.append("\n")
            elif elem.tag == f"{w_ns}tab":
                texts.append("\t")
        line = "".join(texts).strip()
        if line:
            blocks.append((style, line))
    return blocks


def blocks_to_html(title: str, blocks: list[tuple[str, str]], preformatted: bool = False) -> str:
    body: list[str] = []
    for style, text in blocks:
        esc = html_lib.escape(text).replace("\n", "<br/>")
        if style == "h1":
            body.append(f"<h1>{esc}</h1>")
        elif style == "h2":
            body.append(f"<h2>{esc}</h2>")
        elif style == "code" or preformatted:
            body.append(f"<pre>{html_lib.escape(text)}</pre>")
        else:
            body.append(f"<p>{esc}</p>")
    return (
        "<!doctype html><html><head><meta charset='utf-8'>"
        f"<title>{html_lib.escape(title)}</title>"
        "<style>body{font-family:'Segoe UI',system-ui,sans-serif;max-width:800px;"
        "margin:40px auto;padding:0 24px;line-height:1.55;color:#1b1b1f;font-size:14px;}"
        "h1{font-size:22px;margin:18px 0 10px;}h2{font-size:17px;margin:14px 0 8px;}"
        "pre{background:#f5f5f7;padding:12px 14px;border-radius:8px;white-space:pre-wrap;"
        "font-family:Consolas,monospace;font-size:12.5px;}</style></head>"
        f"<body>{''.join(body)}</body></html>"
    )


def blocks_to_markdown(blocks: list[tuple[str, str]]) -> str:
    out: list[str] = []
    for style, text in blocks:
        if style == "h1":
            out.append(f"# {text}")
        elif style == "h2":
            out.append(f"## {text}")
        elif style == "code":
            out.append(f"```\n{text}\n```")
        else:
            out.append(text)
    return "\n\n".join(out) + "\n"


def blocks_to_rtf(blocks: list[tuple[str, str]]) -> str:
    def rtf_esc(s: str) -> str:
        res = []
        for ch in s:
            code = ord(ch)
            if ch in ("\\", "{", "}"):
                res.append("\\" + ch)
            elif ch == "\n":
                res.append("\\line ")
            elif code > 127:
                res.append(f"\\u{code}?")
            else:
                res.append(ch)
        return "".join(res)

    parts = [r"{\rtf1\ansi\deff0{\fonttbl{\f0 Segoe UI;}}\fs22 "]
    for style, text in blocks:
        if style == "h1":
            parts.append(r"\pard\sa180\b\fs32 " + rtf_esc(text) + r"\b0\fs22\par ")
        elif style == "h2":
            parts.append(r"\pard\sa140\b\fs26 " + rtf_esc(text) + r"\b0\fs22\par ")
        else:
            parts.append(r"\pard\sa120 " + rtf_esc(text) + r"\par ")
    parts.append("}")
    return "".join(parts)


def html_to_pdf(html_content: str, dest: Path) -> None:
    browser = find_browser_exe()
    if browser:
        with tempfile.TemporaryDirectory() as tmp:
            tmp_html = Path(tmp) / "input.html"
            tmp_html.write_text(html_content, encoding="utf-8")
            cmd = [
                browser,
                "--headless",
                "--disable-gpu",
                "--no-pdf-header-footer",
                f"--print-to-pdf={dest}",
                tmp_html.as_uri(),
            ]
            proc = subprocess.run(
                cmd,
                stdout=subprocess.PIPE,
                stderr=subprocess.PIPE,
                creationflags=CREATE_NO_WINDOW,
                timeout=30,
            )
            if proc.returncode == 0 and dest.is_file() and dest.stat().st_size > 0:
                return

    story = pymupdf.Story(html=html_content)
    writer = pymupdf.DocumentWriter(str(dest))
    mediabox = pymupdf.paper_rect("letter")
    where = mediabox + (54, 54, -54, -54)
    more = 1
    while more:
        dev = writer.begin_page(mediabox)
        more, _ = story.place(where)
        story.draw(dev, None)
        writer.end_page()
    writer.close()


def markdown_to_blocks(md_text: str) -> list[tuple[str, str]]:
    blocks: list[tuple[str, str]] = []
    in_code = False
    code_buf: list[str] = []
    for raw in md_text.splitlines():
        line = raw.rstrip()
        if line.strip().startswith("```"):
            if in_code:
                blocks.append(("code", "\n".join(code_buf)))
                code_buf.clear()
                in_code = False
            else:
                in_code = True
            continue
        if in_code:
            code_buf.append(line)
            continue
        stripped = line.strip()
        if not stripped:
            continue
        if stripped.startswith("# "):
            blocks.append(("h1", stripped[2:].strip()))
        elif stripped.startswith("## "):
            blocks.append(("h2", stripped[3:].strip()))
        elif stripped.startswith("### "):
            blocks.append(("h2", stripped[4:].strip()))
        else:
            cleaned = re.sub(r"[`*_]{1,2}", "", stripped)
            blocks.append(("p", cleaned))
    if code_buf:
        blocks.append(("code", "\n".join(code_buf)))
    return blocks


def strip_html_to_blocks(html_text: str) -> list[tuple[str, str]]:
    from bs4 import BeautifulSoup

    soup = BeautifulSoup(html_text, "html.parser")
    for tag in soup(["script", "style"]):
        tag.decompose()
    blocks: list[tuple[str, str]] = []
    for el in soup.find_all(["h1", "h2", "h3", "p", "li", "pre"]):
        txt = el.get_text(" ", strip=True)
        if not txt:
            continue
        if el.name == "h1":
            blocks.append(("h1", txt))
        elif el.name in ("h2", "h3"):
            blocks.append(("h2", txt))
        elif el.name == "pre":
            blocks.append(("code", el.get_text()))
        else:
            blocks.append(("p", txt))
    if not blocks:
        plain = soup.get_text("\n", strip=True)
        for line in plain.splitlines():
            if line.strip():
                blocks.append(("p", line.strip()))
    return blocks


def convert_image_source(src: Path, target_fmt: str, out_dir: Path | None) -> tuple[Path, str]:
    fmt = target_fmt.upper()
    dest = unique_output_path(src, fmt, out_dir)
    if fmt == "DOCX":
        im = load_image_any(src)
        buf = io.BytesIO()
        im.save(buf, format="PNG")
        build_docx_from_blocks(dest, images=[(buf.getvalue(), im.width, im.height, "png")])
        return dest, f"Saved {dest.name}"

    if src.suffix.lower() == ".gif" and fmt in ("MP4", "WEBM", "MOV") and is_animated_gif(src):
        return convert_media_ffmpeg(src, fmt, out_dir)

    im = load_image_any(src)
    save_image_target(im, dest, fmt)
    return dest, f"Saved {dest.name}"


def convert_pdf_source(src: Path, target_fmt: str, out_dir: Path | None) -> tuple[Path, str]:
    fmt = target_fmt.upper()
    doc = pymupdf.open(str(src))
    try:
        if fmt in ("PNG", "JPG", "WEBP", "TIFF", "BMP"):
            zoom = 200.0 / 72.0
            mat = pymupdf.Matrix(zoom, zoom)
            if len(doc) == 1:
                dest = unique_output_path(src, fmt, out_dir)
                pix = doc[0].get_pixmap(matrix=mat, alpha=(fmt in ("PNG", "WEBP")))
                im = Image.open(io.BytesIO(pix.tobytes("png")))
                save_image_target(im, dest, fmt)
                return dest, f"Saved {dest.name}"

            folder = unique_output_dir(src, "pages", out_dir)
            ext_lower = fmt.lower()
            for i, page in enumerate(doc, start=1):
                pix = page.get_pixmap(matrix=mat, alpha=(fmt in ("PNG", "WEBP")))
                im = Image.open(io.BytesIO(pix.tobytes("png")))
                save_image_target(im, folder / f"page_{i:03d}.{ext_lower}", fmt)
            return folder, f"Saved {len(doc)} pages in {folder.name}/"

        dest = unique_output_path(src, fmt, out_dir)
        if fmt == "TXT":
            txt = "\n\n".join(page.get_text("text").strip() for page in doc).strip()
            dest.write_text(txt + "\n", encoding="utf-8")
            return dest, f"Saved {dest.name}"
        if fmt == "MD":
            try:
                import pymupdf4llm

                md_text = pymupdf4llm.to_markdown(doc)
            except Exception:
                md_text = "\n\n".join(page.get_text("text").strip() for page in doc).strip()
            dest.write_text(md_text, encoding="utf-8")
            return dest, f"Saved {dest.name}"
        if fmt == "HTML":
            pages_html = [page.get_text("html") for page in doc]
            full_html = (
                "<!doctype html><html><head><meta charset='utf-8'>"
                f"<title>{html_lib.escape(src.stem)}</title></head><body>"
                + "<hr/>".join(pages_html)
                + "</body></html>"
            )
            dest.write_text(full_html, encoding="utf-8")
            return dest, f"Saved {dest.name}"
        if fmt == "DOCX":
            blocks: list[tuple[str, str]] = []
            for idx, page in enumerate(doc, start=1):
                if len(doc) > 1:
                    blocks.append(("h2", f"Page {idx}"))
                for para in page.get_text("text").split("\n\n"):
                    clean = " ".join(para.split())
                    if clean:
                        blocks.append(("p", clean))
            build_docx_from_blocks(dest, paragraphs=blocks)
            return dest, f"Saved {dest.name}"
    finally:
        doc.close()

    raise ValueError(f"Unsupported PDF target: {target_fmt}")


def word_com_convert_to_pdf(src: Path, dest: Path) -> bool:
    try:
        import pythoncom
        import win32com.client

        pythoncom.CoInitialize()
        word = win32com.client.DispatchEx("Word.Application")
        word.Visible = False
        word.DisplayAlerts = 0
        try:
            doc = word.Documents.Open(str(src.resolve()), ReadOnly=True)
            try:
                doc.SaveAs2(str(dest.resolve()), FileFormat=17)  # wdFormatPDF
            finally:
                doc.Close(False)
        finally:
            word.Quit()
        return dest.is_file() and dest.stat().st_size > 0
    except Exception:
        return False


def convert_document_source(src: Path, target_fmt: str, out_dir: Path | None) -> tuple[Path, str]:
    fmt = target_fmt.upper()
    ext = src.suffix.lower().lstrip(".")

    if ext in ("docx", "doc"):
        if fmt == "PDF":
            dest = unique_output_path(src, "pdf", out_dir)
            if word_com_convert_to_pdf(src, dest):
                return dest, f"Saved {dest.name}"
            if ext == "docx":
                blocks = extract_docx_blocks(src)
                html_to_pdf(blocks_to_html(src.stem, blocks), dest)
                return dest, f"Saved {dest.name}"
            raise RuntimeError("Could not convert legacy .doc without Word.")

        if fmt in ("PNG", "JPG"):
            with tempfile.TemporaryDirectory() as tmp:
                tmp_pdf = Path(tmp) / f"{src.stem}.pdf"
                if not word_com_convert_to_pdf(src, tmp_pdf):
                    blocks = extract_docx_blocks(src)
                    html_to_pdf(blocks_to_html(src.stem, blocks), tmp_pdf)
                return convert_pdf_source(tmp_pdf, fmt, out_dir)

        blocks = extract_docx_blocks(src)
    elif ext in ("md", "markdown"):
        blocks = markdown_to_blocks(src.read_text(encoding="utf-8", errors="replace"))
    elif ext in ("html", "htm"):
        raw_html = src.read_text(encoding="utf-8", errors="replace")
        if fmt == "PDF":
            dest = unique_output_path(src, "pdf", out_dir)
            html_to_pdf(raw_html, dest)
            return dest, f"Saved {dest.name}"
        if fmt in ("PNG", "JPG", "WEBP"):
            with tempfile.TemporaryDirectory() as tmp:
                tmp_pdf = Path(tmp) / f"{src.stem}.pdf"
                html_to_pdf(raw_html, tmp_pdf)
                return convert_pdf_source(tmp_pdf, fmt, out_dir)
        blocks = strip_html_to_blocks(raw_html)
    else:
        raw_text = src.read_text(encoding="utf-8", errors="replace")
        if ext == "rtf":
            raw_text = re.sub(r"\\[a-zA-Z]+\d* ?|[{}]", "", raw_text)
        blocks = [("code" if ext in CODE_TEXT_EXTS else "p", raw_text)]

    dest = unique_output_path(src, fmt, out_dir)
    if fmt == "TXT":
        dest.write_text("\n\n".join(t for _, t in blocks) + "\n", encoding="utf-8")
    elif fmt == "MD":
        dest.write_text(blocks_to_markdown(blocks), encoding="utf-8")
    elif fmt == "HTML":
        dest.write_text(blocks_to_html(src.stem, blocks, preformatted=(ext in CODE_TEXT_EXTS)), encoding="utf-8")
    elif fmt == "RTF":
        dest.write_text(blocks_to_rtf(blocks), encoding="utf-8")
    elif fmt == "DOCX":
        build_docx_from_blocks(dest, paragraphs=blocks)
    elif fmt == "JSON":
        payload = [{"type": s, "text": t} for s, t in blocks]
        dest.write_text(json.dumps(payload, indent=2, ensure_ascii=False), encoding="utf-8")
    elif fmt == "CSV":
        with dest.open("w", newline="", encoding="utf-8") as fh:
            w = csv.writer(fh)
            w.writerow(["type", "text"])
            for s, t in blocks:
                w.writerow([s, t])
    elif fmt == "PDF":
        html_to_pdf(blocks_to_html(src.stem, blocks, preformatted=(ext in CODE_TEXT_EXTS)), dest)
    elif fmt in ("PNG", "JPG"):
        with tempfile.TemporaryDirectory() as tmp:
            tmp_pdf = Path(tmp) / f"{src.stem}.pdf"
            html_to_pdf(blocks_to_html(src.stem, blocks, preformatted=(ext in CODE_TEXT_EXTS)), tmp_pdf)
            return convert_pdf_source(tmp_pdf, fmt, out_dir)
    else:
        raise ValueError(f"Unsupported document target: {target_fmt}")

    return dest, f"Saved {dest.name}"


def load_structured_data(src: Path) -> Any:
    ext = src.suffix.lower().lstrip(".")
    raw = src.read_text(encoding="utf-8", errors="replace")
    if ext == "json":
        return json.loads(raw)
    if ext in ("yaml", "yml"):
        return yaml.safe_load(raw)
    if ext in ("csv", "tsv"):
        delim = "\t" if ext == "tsv" else ","
        with io.StringIO(raw) as buf:
            return list(csv.DictReader(buf, delimiter=delim))
    if ext == "xml":
        root = ET.fromstring(raw)

        def elem_to_obj(el: ET.Element) -> Any:
            children = list(el)
            if not children:
                return el.text or ""
            out: dict[str, Any] = {}
            for c in children:
                val = elem_to_obj(c)
                if c.tag in out:
                    if not isinstance(out[c.tag], list):
                        out[c.tag] = [out[c.tag]]
                    out[c.tag].append(val)
                else:
                    out[c.tag] = val
            return out

        return {root.tag: elem_to_obj(root)}
    raise ValueError(f"Unsupported structured source: {ext}")


def obj_to_xml(data: Any, root_name: str = "root") -> str:
    def build(tag: str, val: Any) -> ET.Element:
        clean_tag = re.sub(r"[^a-zA-Z0-9_.-]", "_", str(tag)) or "item"
        el = ET.Element(clean_tag)
        if isinstance(val, dict):
            for k, v in val.items():
                el.append(build(k, v))
        elif isinstance(val, list):
            for item in val:
                el.append(build("item", item))
        else:
            el.text = "" if val is None else str(val)
        return el

    root = build(root_name, data)
    ET.indent(root, space="  ")
    return ET.tostring(root, encoding="unicode")


def convert_data_source(src: Path, target_fmt: str, out_dir: Path | None) -> tuple[Path, str]:
    fmt = target_fmt.upper()
    data = load_structured_data(src)
    dest = unique_output_path(src, fmt, out_dir)

    if fmt == "JSON":
        dest.write_text(json.dumps(data, indent=2, ensure_ascii=False), encoding="utf-8")
        return dest, f"Saved {dest.name}"
    if fmt == "YAML":
        dest.write_text(yaml.safe_dump(data, allow_unicode=True, sort_keys=False), encoding="utf-8")
        return dest, f"Saved {dest.name}"
    if fmt == "XML":
        dest.write_text(obj_to_xml(data, src.stem or "root"), encoding="utf-8")
        return dest, f"Saved {dest.name}"
    if fmt == "CSV":
        rows = data if isinstance(data, list) else [data]
        flat_rows = [r if isinstance(r, dict) else {"value": r} for r in rows]
        keys: list[str] = []
        for r in flat_rows:
            for k in r.keys():
                if k not in keys:
                    keys.append(str(k))
        with dest.open("w", newline="", encoding="utf-8") as fh:
            w = csv.DictWriter(fh, fieldnames=keys or ["value"])
            w.writeheader()
            for r in flat_rows:
                w.writerow({str(k): r.get(k, "") for k in (keys or ["value"])})
        return dest, f"Saved {dest.name}"

    pretty = json.dumps(data, indent=2, ensure_ascii=False)
    blocks = [("h1", src.name), ("code", pretty)]
    if fmt == "TXT":
        dest.write_text(pretty + "\n", encoding="utf-8")
    elif fmt == "MD":
        dest.write_text(blocks_to_markdown(blocks), encoding="utf-8")
    elif fmt == "HTML":
        dest.write_text(blocks_to_html(src.stem, blocks, preformatted=True), encoding="utf-8")
    elif fmt == "DOCX":
        build_docx_from_blocks(dest, paragraphs=blocks)
    elif fmt == "PDF":
        html_to_pdf(blocks_to_html(src.stem, blocks, preformatted=True), dest)
    else:
        raise ValueError(f"Unsupported data target: {target_fmt}")
    return dest, f"Saved {dest.name}"


def convert_media_ffmpeg(src: Path, target_fmt: str, out_dir: Path | None) -> tuple[Path, str]:
    ffmpeg = find_ffmpeg()
    fmt = target_fmt.upper()
    dest = unique_output_path(src, fmt, out_dir)
    src_ext = src.suffix.lower().lstrip(".")

    cmd = [ffmpeg, "-y", "-hide_banner", "-loglevel", "error", "-i", str(src)]
    if fmt == "JPG":
        cmd = [
            ffmpeg, "-y", "-hide_banner", "-loglevel", "error",
            "-ss", "00:00:00.3", "-i", str(src),
            "-frames:v", "1", "-vf", "format=yuvj420p", "-q:v", "2", str(dest),
        ]
    elif fmt == "GIF":
        vf = "fps=15,scale='min(720,iw)':-1:flags=lanczos,split[s0][s1];[s0]palettegen[p];[s1][p]paletteuse"
        cmd += ["-vf", vf, "-loop", "0", str(dest)]
    elif fmt == "WEBP":
        cmd += ["-vcodec", "libwebp", "-lossless", "0", "-q:v", "80", "-loop", "0", "-an", str(dest)]
    elif fmt in ("MP3", "WAV", "FLAC", "AAC", "M4A", "OGG", "OPUS", "WMA"):
        codec_map = {
            "MP3": ["-vn", "-c:a", "libmp3lame", "-q:a", "2"],
            "WAV": ["-vn", "-c:a", "pcm_s16le"],
            "FLAC": ["-vn", "-c:a", "flac"],
            "AAC": ["-vn", "-c:a", "aac", "-b:a", "192k"],
            "M4A": ["-vn", "-c:a", "aac", "-b:a", "192k"],
            "OGG": ["-vn", "-c:a", "libvorbis", "-q:a", "5"],
            "OPUS": ["-vn", "-c:a", "libopus", "-b:a", "160k"],
            "WMA": ["-vn", "-c:a", "wmav2", "-b:a", "192k"],
        }
        cmd += codec_map[fmt] + [str(dest)]
    elif src_ext in AUDIO_EXTS and fmt in ("MP4", "WEBM"):
        cmd = [
            ffmpeg, "-y", "-hide_banner", "-loglevel", "error",
            "-f", "lavfi", "-i", "color=c=#141418:s=1280x720:r=24",
            "-i", str(src),
            "-filter_complex", "[1:a]showwaves=s=1280x260:mode=cline:rate=24:colors=#FF4716|#FF8A65[sw];[0:v][sw]overlay=(W-w)/2:(H-h)/2[v]",
            "-map", "[v]", "-map", "1:a",
            "-c:v", "libx264" if fmt == "MP4" else "libvpx-vp9",
            "-pix_fmt", "yuv420p",
            "-c:a", "aac" if fmt == "MP4" else "libopus",
            "-shortest", str(dest),
        ]
    elif fmt in ("MP4", "MOV", "MKV", "AVI"):
        cmd += ["-c:v", "libx264", "-preset", "fast", "-crf", "21", "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "192k"]
        if fmt == "MP4":
            cmd += ["-movflags", "+faststart"]
        cmd.append(str(dest))
    elif fmt == "WEBM":
        cmd += ["-c:v", "libvpx-vp9", "-crf", "30", "-b:v", "0", "-c:a", "libopus", "-b:a", "160k", str(dest)]
    else:
        raise ValueError(f"Unsupported media target: {target_fmt}")

    proc = subprocess.run(
        cmd,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        creationflags=CREATE_NO_WINDOW,
        timeout=300,
    )
    if proc.returncode != 0 and fmt == "JPG":
        # Retry from frame 0 if video is shorter than seek offset
        retry_cmd = [
            ffmpeg, "-y", "-hide_banner", "-loglevel", "error",
            "-i", str(src),
            "-frames:v", "1", "-vf", "format=yuvj420p", "-q:v", "2", str(dest),
        ]
        proc = subprocess.run(
            retry_cmd,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            creationflags=CREATE_NO_WINDOW,
            timeout=120,
        )
    if proc.returncode != 0:
        err = proc.stderr.decode("utf-8", errors="replace").strip()
        raise RuntimeError(f"ffmpeg failed: {err or proc.returncode}")
    return dest, f"Saved {dest.name}"


def convert_single_file(path_str: str, target_fmt: str, out_dir_str: str | None = None) -> dict[str, Any]:
    src = Path(path_str)
    if not src.is_file():
        return {"ok": False, "error": f"File not found: {path_str}"}

    info = inspect_file(path_str)
    if not info.get("supported"):
        return {"ok": False, "error": f"Unsupported file type: {src.suffix or src.name}"}

    out_dir = Path(out_dir_str) if out_dir_str else None
    cat = info["category"]

    if cat in ("image", "animation") and src.suffix.lower() != ".gif":
        dest, msg = convert_image_source(src, target_fmt, out_dir)
    elif cat == "animation":
        dest, msg = convert_image_source(src, target_fmt, out_dir)
    elif src.suffix.lower() == ".pdf":
        dest, msg = convert_pdf_source(src, target_fmt, out_dir)
    elif cat in ("document", "text"):
        dest, msg = convert_document_source(src, target_fmt, out_dir)
    elif cat == "data":
        dest, msg = convert_data_source(src, target_fmt, out_dir)
    elif cat in ("video", "audio"):
        dest, msg = convert_media_ffmpeg(src, target_fmt, out_dir)
    else:
        return {"ok": False, "error": f"No converter for category {cat}"}

    return {"ok": True, "output_path": str(dest), "message": msg}


def handle_request(req: dict[str, Any]) -> dict[str, Any]:
    req_id = req.get("id", str(uuid.uuid4()))
    action = req.get("action")
    try:
        if action == "ping":
            return {"id": req_id, "ok": True, "pong": True}
        if action == "inspect":
            paths = req.get("paths") or ([req["path"]] if req.get("path") else [])
            if not paths:
                return {"id": req_id, "ok": True, "supported": False}
            first = inspect_file(paths[0])
            if not first.get("supported"):
                return {"id": req_id, "ok": True, **first}
            if len(paths) > 1:
                first["batch_count"] = len(paths)
                first["name"] = f"{len(paths)} files ({first['name']}...)"
            return {"id": req_id, "ok": True, **first}
        if action == "convert":
            paths = req.get("paths") or ([req["path"]] if req.get("path") else [])
            target = req["target"]
            out_dir = req.get("out_dir")
            results = []
            for p in paths:
                res = convert_single_file(p, target, out_dir)
                if not res.get("ok"):
                    return {"id": req_id, **res}
                results.append(res)
            if len(results) == 1:
                return {"id": req_id, **results[0]}
            return {
                "id": req_id,
                "ok": True,
                "output_path": results[0]["output_path"],
                "message": f"Converted {len(results)} files to {target.upper()}",
            }
        return {"id": req_id, "ok": False, "error": f"Unknown action: {action}"}
    except Exception as exc:
        return {"id": req_id, "ok": False, "error": str(exc)}


def serve_stdio() -> None:
    if hasattr(sys.stdin, "reconfigure"):
        sys.stdin.reconfigure(encoding="utf-8")
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    rpc_out = sys.stdout
    sys.stdout = sys.stderr
    for raw_line in sys.stdin:
        line = raw_line.strip()
        if not line:
            continue
        try:
            req = json.loads(line)
        except Exception as exc:
            resp = {"id": None, "ok": False, "error": f"Invalid JSON: {exc}"}
        else:
            resp = handle_request(req)
        rpc_out.write(json.dumps(resp, ensure_ascii=False) + "\n")
        rpc_out.flush()


def main() -> None:
    parser = argparse.ArgumentParser(description="ShiftConvert file conversion worker")
    parser.add_argument("--inspect", help="Inspect a file and print supported targets")
    parser.add_argument("--convert", nargs=2, metavar=("PATH", "TARGET"), help="Convert a file")
    parser.add_argument("--out-dir", help="Optional output folder")
    args = parser.parse_args()

    if args.inspect:
        print(json.dumps(inspect_file(args.inspect), indent=2, ensure_ascii=False))
        return
    if args.convert:
        res = convert_single_file(args.convert[0], args.convert[1], args.out_dir)
        print(json.dumps(res, indent=2, ensure_ascii=False))
        sys.exit(0 if res.get("ok") else 1)
    serve_stdio()


if __name__ == "__main__":
    main()
