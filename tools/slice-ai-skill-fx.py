#!/usr/bin/env python3
"""Slice unified Nano Banana skill wordmarks & circular action buttons, and generate
3 procedural additive RGBA VFX primitives (fx_ring, fx_glow, fx_spark).

Usage:
    python tools/slice-ai-skill-fx.py <wordmarks_2x2> <buttons_2x2> [--preview <path>]

Outputs all 11 PNGs to content/art/skills/ and syncs them to
src/Mahjong.Client/content/art/skills/.
"""

from __future__ import annotations

import argparse
import importlib.util
import shutil
from pathlib import Path

import numpy as np
from PIL import Image

REPO_ROOT = Path(__file__).resolve().parent.parent
OUT_DIR = REPO_ROOT / "content" / "art" / "skills"
CLIENT_OUT_DIR = REPO_ROOT / "src" / "Mahjong.Client" / "content" / "art" / "skills"


def _load_ui_slicer():
    spec = importlib.util.spec_from_file_location("slice_ai_ui_kit", REPO_ROOT / "tools" / "slice-ai-ui-kit.py")
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


def crop_height_keep_aspect(rgba: Image.Image, box: tuple[int, int, int, int], target_h: int = 220, pad: int = 8) -> Image.Image:
    crop = rgba.crop(box)
    inner_h = max(1, target_h - pad * 2)
    scale = inner_h / crop.height
    inner_w = max(1, int(round(crop.width * scale)))
    resized = crop.resize((inner_w, inner_h), Image.Resampling.LANCZOS)
    canvas = Image.new("RGBA", (inner_w + pad * 2, target_h), (0, 0, 0, 0))
    canvas.paste(resized, (pad, pad))
    return canvas


def crop_square_circle(rgba: Image.Image, box: tuple[int, int, int, int], size: int = 128, pad: int = 4) -> Image.Image:
    x0, y0, x1, y1 = box
    side = max(x1 - x0, y1 - y0)
    cx, cy = (x0 + x1) // 2, (y0 + y1) // 2
    sq = side + pad * 2
    crop_box = (
        max(0, cx - sq // 2),
        max(0, cy - sq // 2),
        min(rgba.width, cx - sq // 2 + sq),
        min(rgba.height, cy - sq // 2 + sq),
    )
    return rgba.crop(crop_box).resize((size, size), Image.Resampling.LANCZOS)


def make_fx_ring(size: int = 256) -> Image.Image:
    """Ornate crisp double-layered white shockwave ring with soft bloom (for Additive tint)."""
    yy, xx = np.mgrid[0:size, 0:size].astype(np.float32)
    c = (size - 1) * 0.5
    dist = np.hypot(xx - c, yy - c) / (size * 0.5)
    outer_core = np.exp(-((dist - 0.78) / 0.042) ** 2)
    outer_halo = 0.52 * np.exp(-((dist - 0.76) / 0.115) ** 2)
    inner_core = 0.65 * np.exp(-((dist - 0.60) / 0.024) ** 2)
    inner_fade = np.clip((dist - 0.40) / 0.18, 0.0, 1.0)
    outer_fade = np.clip((0.99 - dist) / 0.09, 0.0, 1.0)
    alpha = np.clip((outer_core + outer_halo + inner_core) * inner_fade * outer_fade, 0.0, 1.0)
    rgb = np.full((size, size, 3), 255, dtype=np.uint8)
    a = (alpha * 255.0).round().astype(np.uint8)
    return Image.fromarray(np.dstack([rgb, a]), mode="RGBA")


def make_fx_glow(size: int = 256) -> Image.Image:
    """Rich Gaussian radial bloom orb reaching exact zero at border (for Additive tint)."""
    yy, xx = np.mgrid[0:size, 0:size].astype(np.float32)
    c = (size - 1) * 0.5
    dist = np.hypot(xx - c, yy - c) / (size * 0.48)
    core = np.exp(-(dist / 0.34) ** 2) * 0.85
    mid = np.exp(-(dist / 0.62) ** 2) * 0.55
    edge = np.clip((1.0 - dist) / 0.18, 0.0, 1.0)
    alpha = np.clip((core + mid) * edge, 0.0, 1.0)
    rgb = np.full((size, size, 3), 255, dtype=np.uint8)
    a = (alpha * 255.0).round().astype(np.uint8)
    return Image.fromarray(np.dstack([rgb, a]), mode="RGBA")


def make_fx_spark(size: int = 64) -> Image.Image:
    """Crisp 4-point diamond/star glint with luminous core (for CPUParticles2D Add blend)."""
    yy, xx = np.mgrid[0:size, 0:size].astype(np.float32)
    c = (size - 1) * 0.5
    dx = np.abs(xx - c) / (size * 0.48)
    dy = np.abs(yy - c) / (size * 0.48)
    r = np.hypot(dx, dy)
    spike_x = np.exp(-(dy / 0.09) ** 2) * np.exp(-(dx / 0.78) ** 2)
    spike_y = np.exp(-(dx / 0.09) ** 2) * np.exp(-(dy / 0.78) ** 2)
    core = np.exp(-(r / 0.25) ** 2)
    edge = np.clip((1.0 - r) / 0.14, 0.0, 1.0)
    alpha = np.clip((core + 0.92 * np.maximum(spike_x, spike_y)) * edge, 0.0, 1.0)
    rgb = np.full((size, size, 3), 255, dtype=np.uint8)
    a = (alpha * 255.0).round().astype(np.uint8)
    return Image.fromarray(np.dstack([rgb, a]), mode="RGBA")


def make_fx_sunburst(size: int = 384) -> Image.Image:
    """12-beam alternating long/short radial god-ray starburst fading cleanly to zero."""
    yy, xx = np.mgrid[0:size, 0:size].astype(np.float32)
    c = (size - 1) * 0.5
    dx = xx - c
    dy = yy - c
    dist = np.hypot(dx, dy) / (size * 0.485)
    angle = np.arctan2(dy, dx)
    # 12 alternating sharp/wide beams.
    rays_major = np.power(np.maximum(0.0, np.cos(angle * 6.0)), 6.0)
    rays_minor = np.power(np.maximum(0.0, np.cos(angle * 6.0 + np.pi / 1.0)), 10.0) * 0.72
    ray_reach_major = np.exp(-(dist / 0.88) ** 2)
    ray_reach_minor = np.exp(-(dist / 0.64) ** 2)
    rays = rays_major * ray_reach_major + rays_minor * ray_reach_minor
    core = np.exp(-(dist / 0.28) ** 2) * 0.92
    edge = np.clip((1.0 - dist) / 0.20, 0.0, 1.0)
    alpha = np.clip((core + rays * 0.95) * edge, 0.0, 1.0)
    rgb = np.full((size, size, 3), 255, dtype=np.uint8)
    a = (alpha * 255.0).round().astype(np.uint8)
    return Image.fromarray(np.dstack([rgb, a]), mode="RGBA")


def make_fx_slash(width: int = 512, height: int = 160) -> Image.Image:
    """Tapered horizontal energy light-streak with razor core and soft halo."""
    yy, xx = np.mgrid[0:height, 0:width].astype(np.float32)
    nx = (xx - (width - 1) * 0.5) / (width * 0.49)
    ny = (yy - (height - 1) * 0.5) / (height * 0.49)
    ax = np.abs(nx)
    ay = np.abs(ny)
    taper = np.clip(1.0 - ax ** 1.35, 0.0, 1.0)
    core_w = np.maximum(0.03, 0.14 * taper)
    halo_w = np.maximum(0.08, 0.48 * taper)
    core = np.exp(-(ay / core_w) ** 2)
    halo = 0.52 * np.exp(-(ay / halo_w) ** 2)
    edge_x = np.clip((1.0 - ax) / 0.22, 0.0, 1.0)
    edge_y = np.clip((1.0 - ay) / 0.20, 0.0, 1.0)
    alpha = np.clip((core + halo) * (taper ** 0.45) * edge_x * edge_y, 0.0, 1.0)
    rgb = np.full((height, width, 3), 255, dtype=np.uint8)
    a = (alpha * 255.0).round().astype(np.uint8)
    return Image.fromarray(np.dstack([rgb, a]), mode="RGBA")


def _draw_segment_glow(acc: np.ndarray, xx: np.ndarray, yy: np.ndarray, p0: tuple[float, float], p1: tuple[float, float], core_w: float, halo_w: float, weight: float = 1.0) -> None:
    x0, y0 = p0
    x1, y1 = p1
    dx, dy = x1 - x0, y1 - y0
    seg_len2 = max(1e-6, dx * dx + dy * dy)
    t = np.clip(((xx - x0) * dx + (yy - y0) * dy) / seg_len2, 0.0, 1.0)
    px = x0 + t * dx
    py = y0 + t * dy
    d = np.hypot(xx - px, yy - py)
    core = np.exp(-(d / core_w) ** 2)
    halo = 0.55 * np.exp(-(d / halo_w) ** 2)
    np.maximum(acc, (core + halo) * weight, out=acc)


def make_fx_lightning(width: int = 192, height: int = 512) -> Image.Image:
    """Dramatic jagged branching vertical lightning bolt fading to zero at all edges."""
    yy, xx = np.mgrid[0:height, 0:width].astype(np.float32)
    acc = np.zeros((height, width), dtype=np.float32)
    rng = np.random.default_rng(2026)

    # Main trunk from top to bottom with sharp dramatic zig-zags.
    ys = np.linspace(18.0, height - 18.0, 15)
    xs = [width * 0.5]
    for i in range(1, len(ys) - 1):
        jitter = rng.uniform(-34.0, 34.0)
        xs.append(float(np.clip(width * 0.5 + jitter, 34.0, width - 34.0)))
    xs.append(width * 0.5 + 4.0)
    pts = list(zip(xs, ys.tolist()))

    for i in range(len(pts) - 1):
        _draw_segment_glow(acc, xx, yy, pts[i], pts[i + 1], core_w=4.2, halo_w=17.0, weight=1.0)

    # Crisp secondary forks branching off the trunk.
    for idx, side in ((3, -1.0), (5, 1.0), (8, -1.0), (10, 1.0)):
        bx, by = pts[idx]
        for step in range(3):
            nx = float(np.clip(bx + side * rng.uniform(16.0, 28.0), 18.0, width - 18.0))
            ny = float(np.clip(by + rng.uniform(28.0, 48.0), 18.0, height - 18.0))
            _draw_segment_glow(acc, xx, yy, (bx, by), (nx, ny), core_w=2.4 - step * 0.4, halo_w=9.5 - step * 1.5, weight=0.82 - step * 0.22)
            bx, by = nx, ny

    # Smooth fade to exact zero at all 4 borders.
    ex = np.minimum(xx / 18.0, (width - 1 - xx) / 18.0)
    ey = np.minimum(yy / 28.0, (height - 1 - yy) / 28.0)
    edge = np.clip(np.minimum(ex, ey), 0.0, 1.0)
    alpha = np.clip(acc * edge, 0.0, 1.0)
    rgb = np.full((height, width, 3), 255, dtype=np.uint8)
    a = (alpha * 255.0).round().astype(np.uint8)
    return Image.fromarray(np.dstack([rgb, a]), mode="RGBA")


def make_fx_pillar(width: int = 256, height: int = 512) -> Image.Image:
    """Radiant vertical energy sky-pillar with soft streaks and zero edge seams."""
    yy, xx = np.mgrid[0:height, 0:width].astype(np.float32)
    nx = (xx - (width - 1) * 0.5) / (width * 0.48)
    ny = yy / float(height - 1)
    ax = np.abs(nx)
    core = np.exp(-(ax / 0.22) ** 2) * 0.90
    mid = np.exp(-(ax / 0.48) ** 2) * 0.52
    # Subtle fine vertical light-stream striations.
    streaks = 0.22 * (0.5 + 0.5 * np.cos(nx * 26.0)) * np.exp(-(ax / 0.62) ** 2)
    # Stronger base, smoothly tapering upward and fading to 0 at bottom/top.
    vert = np.clip(ny / 0.45, 0.0, 1.0) * np.clip((1.0 - ny) / 0.08, 0.0, 1.0)
    # Also gently fade extreme horizontal edges.
    edge_x = np.clip((1.0 - ax) / 0.18, 0.0, 1.0)
    alpha = np.clip((core + mid + streaks) * (vert ** 0.72) * edge_x, 0.0, 1.0)
    rgb = np.full((height, width, 3), 255, dtype=np.uint8)
    a = (alpha * 255.0).round().astype(np.uint8)
    return Image.fromarray(np.dstack([rgb, a]), mode="RGBA")


def crop_quadrant_height(rgba: Image.Image, row: int, col: int, target_h: int = 240, pad: int = 8) -> Image.Image:
    """Slice one 2x2 quadrant and tighten to its alpha bbox (preserves detached splash droplets/sparks)."""
    w, h = rgba.size
    mx, my = w // 2, h // 2
    qx0 = 0 if col == 0 else mx
    qx1 = mx if col == 0 else w
    qy0 = 0 if row == 0 else my
    qy1 = my if row == 0 else h
    quad = rgba.crop((qx0, qy0, qx1, qy1))
    arr = np.asarray(quad)
    ys, xs = np.nonzero(arr[:, :, 3] > 24)
    if ys.size == 0:
        raise RuntimeError(f"Quadrant ({row}, {col}) is empty after chroma-keying")
    box = (int(xs.min()), int(ys.min()), int(xs.max()) + 1, int(ys.max()) + 1)
    return crop_height_keep_aspect(quad, box, target_h=target_h, pad=pad)


def crop_quadrant_square(rgba: Image.Image, row: int, col: int, size: int = 160, pad: int = 6) -> Image.Image:
    """Slice one 2x2 quadrant, tighten to its alpha bbox, and center-fit symmetrically inside a square."""
    w, h = rgba.size
    mx, my = w // 2, h // 2
    qx0 = 0 if col == 0 else mx
    qx1 = mx if col == 0 else w
    qy0 = 0 if row == 0 else my
    qy1 = my if row == 0 else h
    quad = rgba.crop((qx0, qy0, qx1, qy1))
    arr = np.asarray(quad)
    ys, xs = np.nonzero(arr[:, :, 3] > 24)
    if ys.size == 0:
        raise RuntimeError(f"Quadrant ({row}, {col}) is empty after chroma-keying")
    x0, y0, x1, y1 = int(xs.min()), int(ys.min()), int(xs.max()) + 1, int(ys.max()) + 1
    cropped = quad.crop((x0, y0, x1, y1))
    inner = max(1, size - pad * 2)
    scale = inner / max(cropped.width, cropped.height)
    nw = max(1, int(round(cropped.width * scale)))
    nh = max(1, int(round(cropped.height * scale)))
    resized = cropped.resize((nw, nh), Image.Resampling.LANCZOS)
    canvas = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    canvas.paste(resized, ((size - nw) // 2, (size - nh) // 2))
    return canvas


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("wordmarks_sheet", type=Path, nargs="?")
    parser.add_argument("buttons_sheet", type=Path, nargs="?")
    parser.add_argument("--wordmarks-only", type=Path, default=None, help="Slice 2x2 wordmarks sheet via quadrant bbox + regenerate VFX")
    parser.add_argument("--buttons-only", type=Path, default=None, help="Slice 2x2 action buttons sheet via quadrant bbox")
    parser.add_argument("--vfx-only", action="store_true", help="Only regenerate the 7 additive VFX primitives")
    parser.add_argument("--preview", type=Path, default=None)
    args = parser.parse_args()

    slicer = _load_ui_slicer()
    assets: dict[str, Image.Image] = {}

    if args.buttons_only:
        print(f"Keying skill buttons sheet (quadrant mode): {args.buttons_only}")
        btn_rgba = slicer.chroma_key_magenta(Image.open(args.buttons_only))
        assets.update({
            "ui_button_skill_pong.png": crop_quadrant_square(btn_rgba, 0, 0, size=160, pad=6),
            "ui_button_skill_kong.png": crop_quadrant_square(btn_rgba, 0, 1, size=160, pad=6),
            "ui_button_skill_win.png": crop_quadrant_square(btn_rgba, 1, 0, size=160, pad=6),
            "ui_button_skill_pass.png": crop_quadrant_square(btn_rgba, 1, 1, size=160, pad=6),
        })
    elif args.wordmarks_only:
        print(f"Keying wordmarks sheet (quadrant mode): {args.wordmarks_only}")
        wm_rgba = slicer.chroma_key_magenta(Image.open(args.wordmarks_only))
        assets.update({
            "ui_Pong.png": crop_quadrant_height(wm_rgba, 0, 0, target_h=240, pad=8),
            "ui_Kong.png": crop_quadrant_height(wm_rgba, 0, 1, target_h=240, pad=8),
            "ui_Self_Drawn.png": crop_quadrant_height(wm_rgba, 1, 0, target_h=240, pad=8),
            "ui_Rob_Kong.png": crop_quadrant_height(wm_rgba, 1, 1, target_h=240, pad=8),
        })
    elif not args.vfx_only:
        if not args.wordmarks_sheet or not args.buttons_sheet:
            parser.error("Provide wordmarks_sheet and buttons_sheet, --wordmarks-only, or --vfx-only")

        print(f"Keying wordmarks sheet: {args.wordmarks_sheet}")
        wm_rgba = slicer.chroma_key_magenta(Image.open(args.wordmarks_sheet))
        print(f"Keying skill buttons sheet: {args.buttons_sheet}")
        btn_rgba = slicer.chroma_key_magenta(Image.open(args.buttons_sheet))
        btn_boxes = slicer.find_components(btn_rgba, min_area=4000)
        btn_rows = slicer.sort_by_rows(btn_boxes, row_tol=90)
        print("Skill button rows:", [[(b[2] - b[0], b[3] - b[1]) for b in r] for r in btn_rows])
        if [len(r) for r in btn_rows] != [2, 2]:
            raise RuntimeError(f"Expected 2x2 buttons grid, got {[len(r) for r in btn_rows]}")

        assets.update({
            "ui_Pong.png": crop_quadrant_height(wm_rgba, 0, 0, target_h=240, pad=8),
            "ui_Kong.png": crop_quadrant_height(wm_rgba, 0, 1, target_h=240, pad=8),
            "ui_Self_Drawn.png": crop_quadrant_height(wm_rgba, 1, 0, target_h=240, pad=8),
            "ui_Rob_Kong.png": crop_quadrant_height(wm_rgba, 1, 1, target_h=240, pad=8),
            "ui_button_skill_pong.png": crop_square_circle(btn_rgba, btn_rows[0][0], size=160, pad=6),
            "ui_button_skill_kong.png": crop_square_circle(btn_rgba, btn_rows[0][1], size=160, pad=6),
            "ui_button_skill_win.png": crop_square_circle(btn_rgba, btn_rows[1][0], size=160, pad=6),
            "ui_button_skill_pass.png": crop_square_circle(btn_rgba, btn_rows[1][1], size=160, pad=6),
        })

    if not args.buttons_only:
        assets.update({
            "fx_ring.png": make_fx_ring(256),
            "fx_glow.png": make_fx_glow(256),
            "fx_spark.png": make_fx_spark(64),
            "fx_sunburst.png": make_fx_sunburst(384),
            "fx_slash.png": make_fx_slash(512, 160),
            "fx_lightning.png": make_fx_lightning(192, 512),
            "fx_pillar.png": make_fx_pillar(256, 512),
        })

    OUT_DIR.mkdir(parents=True, exist_ok=True)
    CLIENT_OUT_DIR.mkdir(parents=True, exist_ok=True)
    for name, im in assets.items():
        dst = OUT_DIR / name
        im.save(dst, format="PNG")
        shutil.copy2(dst, CLIENT_OUT_DIR / name)

    print(f"Wrote {len(assets)} skill FX & button assets to {OUT_DIR} and synced to {CLIENT_OUT_DIR}")

    if args.preview:
        slicer.build_contact_sheet(assets, args.preview)
        print(f"Saved preview contact sheet to {args.preview}")


if __name__ == "__main__":
    main()
