# Developer contact sheets for the face sliders (plan: alien-face-sliders.md, chunk 2): renders
# head shapes through Blender (face_preview_blender.py) and lays them out with labels. Needs
# numpy and Pillow, and Blender 5.2.
import os
import shutil
import subprocess
import tempfile

import numpy as np
from PIL import Image, ImageDraw, ImageFont

# Blender: the BLENDER environment variable, else Steam's default install.
BLENDER = os.environ.get("BLENDER") or os.path.join(os.environ.get("ProgramFiles(x86)", ""), "Steam", "steamapps", "common",
                                                     "Blender", "blender.exe")
HERE = os.path.dirname(os.path.abspath(__file__))

# Distinct colors for regions (the last is "no region").
PALETTE = np.array([
    (0.90, 0.30, 0.25), (0.25, 0.60, 0.95), (0.35, 0.80, 0.35), (0.95, 0.75, 0.20),
    (0.70, 0.40, 0.90), (0.20, 0.85, 0.85), (0.95, 0.50, 0.75), (0.60, 0.45, 0.25),
    (0.55, 0.75, 0.10), (0.40, 0.40, 0.95),
], np.float32)
NONE_COLOR = np.array((0.55, 0.55, 0.55), np.float32)


def region_colors(masks: np.ndarray) -> np.ndarray:
    """Per-vertex colors blending each region's color by its share (R x V -> V x 3)."""
    colors = masks.T @ PALETTE[:len(masks)]
    rest = np.clip(1.0 - masks.sum(axis=0), 0.0, 1.0)[:, None]
    return colors + rest * NONE_COLOR


def render(triangles: np.ndarray, frames: list[np.ndarray], views: list[str], out_png: str,
           labels: list[str] | None = None, colors: list[np.ndarray] | None = None, columns: int | None = None,
           size: int = 280, title: str = "", focus: list[np.ndarray] | None = None, uvs: np.ndarray | None = None,
           textures: list[str] | None = None) -> None:
    """Renders each frame from each view and writes one sheet: a row of views per frame, or
    with columns set, frames across (one view)."""
    work = tempfile.mkdtemp(prefix="facesheet_")
    try:
        payload = {"triangles": triangles, "frames": np.stack(frames), "views": np.array(views)}
        if colors is not None:
            payload["colors"] = np.stack(colors)
        if focus is not None:
            payload["focus"] = np.stack(focus)
        if textures is not None:
            payload["uvs"] = uvs
            payload["textures"] = np.array(textures)
        np.savez(os.path.join(work, "frames.npz"), **payload)
        result = subprocess.run([BLENDER, "-b", "--python", os.path.join(HERE, "face_preview_blender.py"), "--",
                                 os.path.join(work, "frames.npz"), work, str(size)], capture_output=True, text=True)
        if result.returncode != 0 or "rendered" not in result.stdout:
            raise RuntimeError(f"Blender failed:\n{result.stdout[-3000:]}\n{result.stderr[-3000:]}")
        tiles = [[Image.open(os.path.join(work, f"{f:03d}_{v}.png")).convert("RGB") for v in views] for f in range(len(frames))]
    finally:
        shutil.rmtree(work, ignore_errors=True)

    font = ImageFont.load_default(14)
    cells = [tile for row in tiles for tile in row]
    names = []
    for f in range(len(frames)):
        for v in views:
            label = labels[f] if labels else ""
            names.append(f"{label} {v}" if len(views) > 1 and not columns else label)
    per_row = columns or len(views)
    rows = (len(cells) + per_row - 1) // per_row
    header = 24 if title else 0
    sheet = Image.new("RGB", (per_row * size, header + rows * (size + 18)), (20, 20, 24))
    draw = ImageDraw.Draw(sheet)
    if title:
        draw.text((6, 4), title, fill=(240, 240, 240), font=font)
    for i, cell in enumerate(cells):
        x, y = (i % per_row) * size, header + (i // per_row) * (size + 18)
        sheet.paste(cell, (x, y + 18))
        draw.text((x + 4, y + 2), names[i], fill=(230, 230, 230), font=font)
    os.makedirs(os.path.dirname(os.path.abspath(out_png)), exist_ok=True)
    sheet.save(out_png)
