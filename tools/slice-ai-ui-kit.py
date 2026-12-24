#!/usr/bin/env python3
"""Slice and post-process unified Nano Banana UI sprite sheets into Godot 9-slice PNGs.

Usage:
    python tools/slice-ai-ui-kit.py <buttons_sheet> <panels_sheet> [--preview <path>]

Outputs production PNGs to content/art/ui_v2/ and syncs them to
src/Mahjong.Client/content/art/ui_v2/. Keeps existing icon_*.png intact.
"""

from __future__ import annotations

import argparse
import shutil
from collections import deque
from pathlib import Path

import numpy as np
from PIL import Image, ImageDraw, ImageEnhance

REPO_ROOT = Path(__file__).resolve().parent.parent
OUT_DIR = REPO_ROOT / "content" / "art" / "ui_v2"
CLIENT_OUT_DIR = REPO_ROOT / "src" / "Mahjong.Client" / "content" / "art" / "ui_v2"


def sample_bg_color(rgb: np.ndarray) -> np.ndarray:
    """Sample median background color from the four corners."""
    h, w, _ = rgb.shape
    p = max(4, min(h, w) // 40)
    corners = np.concatenate(
        [
            rgb[:p, :p].reshape(-1, 3),
            rgb[:p, w - p :].reshape(-1, 3),
            rgb[h - p :, :p].reshape(-1, 3),
            rgb[h - p :, w - p :].reshape(-1, 3),
        ],
        axis=0,
    )
    return np.median(corners, axis=0)


def chroma_key_magenta(im: Image.Image) -> Image.Image:
    """Key out #FF00FF magenta background with soft anti-aliased edge and despill.

    Uses magenta excess = min(R, B) - G so coral/red widgets (high R, low B)
    remain completely opaque while pure/JPEG-compressed magenta is removed.
    """
    rgb = np.asarray(im.convert("RGB"), dtype=np.float32)
    bg = sample_bg_color(rgb)
    r, g, b = rgb[:, :, 0], rgb[:, :, 1], rgb[:, :, 2]

    # For pure magenta (#FF00FF), min(R, B) - G ~ 255.
    # For white/grey/emerald/gold/coral, min(R, B) - G <= 0..40.
    magenta_excess = np.minimum(r, b) - g
    bg_dist = np.linalg.norm(rgb - bg[None, None, :], axis=2)

    # Combine excess and color distance for robust soft matting against JPEG ringing.
    # Fully transparent when magenta_excess >= 165 or very close to bg color.
    # Fully opaque when magenta_excess <= 55 and far from bg color.
    low, high = 55.0, 165.0
    alpha_ex = 1.0 - np.clip((magenta_excess - low) / (high - low), 0.0, 1.0)
    alpha_dist = np.clip((bg_dist - 48.0) / 85.0, 0.0, 1.0)
    alpha = np.minimum(alpha_ex, np.maximum(alpha_dist, (magenta_excess < 75.0).astype(np.float32)))

    # Smooth hard near-zero and near-one noise.
    alpha = np.where(alpha < 0.06, 0.0, alpha)
    alpha = np.where(alpha > 0.96, 1.0, alpha)

    # Un-premultiply magenta background color on semi-transparent edge pixels.
    out_rgb = rgb.copy()
    edge = (alpha > 0.0) & (alpha < 0.99)
    a_safe = np.maximum(alpha[edge, None], 0.15)
    unmixed = (rgb[edge] - (1.0 - alpha[edge, None]) * bg[None, :]) / a_safe
    out_rgb[edge] = np.clip(unmixed, 0.0, 255.0)

    # Extra magenta despill on residual boundary pixels (including near-opaque JPEG fringe).
    # Compute 2-pixel neighborhood around transparent pixels so interior coral/red stays untouched.
    is_bg = alpha < 0.25
    near_bg = is_bg.copy()
    for shift in (1, 2):
        near_bg[shift:, :] |= is_bg[:-shift, :]
        near_bg[:-shift, :] |= is_bg[shift:, :]
        near_bg[:, shift:] |= is_bg[:, :-shift]
        near_bg[:, :-shift] |= is_bg[:, shift:]
    spill = (alpha > 0.0) & near_bg & (out_rgb[:, :, 2] > out_rgb[:, :, 1] + 10.0)
    out_rgb[:, :, 0] = np.where(spill, np.minimum(out_rgb[:, :, 0], out_rgb[:, :, 1] + 18.0), out_rgb[:, :, 0])
    out_rgb[:, :, 2] = np.where(spill, np.minimum(out_rgb[:, :, 2], out_rgb[:, :, 1] + 18.0), out_rgb[:, :, 2])

    # Zero out RGB for fully transparent pixels.
    out_rgb[alpha == 0.0] = 0.0

    rgba = np.dstack([out_rgb.astype(np.uint8), (alpha * 255.0).round().astype(np.uint8)])
    return Image.fromarray(rgba, mode="RGBA")


def find_components(rgba: Image.Image, min_area: int = 2000) -> list[tuple[int, int, int, int]]:
    """Find tight bounding boxes of disconnected opaque widgets."""
    arr = np.asarray(rgba)
    mask = arr[:, :, 3] > 32
    h, w = mask.shape

    # Downsample mask by 4x for fast connected-component BFS.
    step = 4
    sh, sw = (h + step - 1) // step, (w + step - 1) // step
    small = np.zeros((sh, sw), dtype=bool)
    for y in range(sh):
        for x in range(sw):
            block = mask[y * step : (y + 1) * step, x * step : (x + 1) * step]
            if block.any():
                small[y, x] = True

    visited = np.zeros_like(small, dtype=bool)
    boxes: list[tuple[int, int, int, int]] = []
    for y in range(sh):
        for x in range(sw):
            if not small[y, x] or visited[y, x]:
                continue
            q = deque([(y, x)])
            visited[y, x] = True
            miny = maxy = y
            minx = maxx = x
            count = 0
            while q:
                cy, cx = q.popleft()
                count += 1
                if cy < miny:
                    miny = cy
                if cy > maxy:
                    maxy = cy
                if cx < minx:
                    minx = cx
                if cx > maxx:
                    maxx = cx
                for dy, dx in ((-1, 0), (1, 0), (0, -1), (0, 1)):
                    ny, nx = cy + dy, cx + dx
                    if 0 <= ny < sh and 0 <= nx < sw and small[ny, nx] and not visited[ny, nx]:
                        visited[ny, nx] = True
                        q.append((ny, nx))
            if count * step * step < min_area:
                continue
            x0 = max(0, minx * step - 2)
            y0 = max(0, miny * step - 2)
            x1 = min(w, (maxx + 1) * step + 2)
            y1 = min(h, (maxy + 1) * step + 2)
            # Tighten on full-res mask.
            sub = mask[y0:y1, x0:x1]
            ys, xs = np.nonzero(sub)
            if ys.size == 0:
                continue
            boxes.append((x0 + int(xs.min()), y0 + int(ys.min()), x0 + int(xs.max()) + 1, y0 + int(ys.max()) + 1))

    return boxes


def sort_by_rows(boxes: list[tuple[int, int, int, int]], row_tol: int = 80) -> list[list[tuple[int, int, int, int]]]:
    """Group boxes into visual rows (top-to-bottom), sorted left-to-right within each row."""
    by_cy = sorted(boxes, key=lambda b: (b[1] + b[3]) / 2.0)
    rows: list[list[tuple[int, int, int, int]]] = []
    for box in by_cy:
        cy = (box[1] + box[3]) / 2.0
        if not rows:
            rows.append([box])
            continue
        prev_cy = np.mean([(b[1] + b[3]) / 2.0 for b in rows[-1]])
        if abs(cy - prev_cy) <= row_tol:
            rows[-1].append(box)
        else:
            rows.append([box])
    for row in rows:
        row.sort(key=lambda b: b[0])
    return rows


def crop_and_resize(sheet: Image.Image, box: tuple[int, int, int, int], size: tuple[int, int], pad: int = 0) -> Image.Image:
    crop = sheet.crop(box)
    tw, th = size
    inner_w, inner_h = tw - pad * 2, th - pad * 2
    resized = crop.resize((inner_w, inner_h), Image.Resampling.LANCZOS)
    if pad == 0:
        return resized
    canvas = Image.new("RGBA", size, (0, 0, 0, 0))
    canvas.paste(resized, (pad, pad))
    return canvas


def smooth_center_h(im: Image.Image, x0: int, x1: int, strength: float = 0.85, feather: int = 16) -> Image.Image:
    """Blend horizontal center slice toward column-averaged profile for seamless 9-slice stretching."""
    arr = np.asarray(im, dtype=np.float32).copy()
    w = arr.shape[1]
    x0 = max(0, x0)
    x1 = min(w, x1)
    profile = np.median(arr[:, x0:x1, :], axis=1, keepdims=True)
    for x in range(x0, x1):
        d_left = x - x0
        d_right = (x1 - 1) - x
        t = min(1.0, min(d_left, d_right) / max(1, feather)) * strength
        arr[:, x, :] = arr[:, x, :] * (1.0 - t) + profile[:, 0, :] * t
    return Image.fromarray(np.clip(arr, 0, 255).astype(np.uint8), mode="RGBA")


def smooth_center_hv(im: Image.Image, margin_x: int, margin_y: int, strength: float = 0.65) -> Image.Image:
    """Gently uniformize the interior 9-slice stretch zone of square cards."""
    arr = np.asarray(im, dtype=np.float32).copy()
    h, w, _ = arr.shape
    ix0, ix1 = margin_x, w - margin_x
    iy0, iy1 = margin_y, h - margin_y
    if ix1 <= ix0 or iy1 <= iy0:
        return im
    # Keep subtle vertical gradient while smoothing horizontal texture noise.
    row_prof = np.median(arr[iy0:iy1, ix0:ix1, :], axis=1, keepdims=True)
    feather = max(8, min(ix1 - ix0, iy1 - iy0) // 6)
    for x in range(ix0, ix1):
        tx = min(1.0, min(x - ix0, (ix1 - 1) - x) / feather)
        arr[iy0:iy1, x, :] = arr[iy0:iy1, x, :] * (1.0 - tx * strength) + row_prof[:, 0, :] * (tx * strength)
    return Image.fromarray(np.clip(arr, 0, 255).astype(np.uint8), mode="RGBA")


def adjust_hsv(im: Image.Image, bright: float = 1.0, sat: float = 1.0) -> Image.Image:
    alpha = im.getchannel("A")
    rgb = im.convert("RGB")
    if sat != 1.0:
        rgb = ImageEnhance.Color(rgb).enhance(sat)
    if bright != 1.0:
        rgb = ImageEnhance.Brightness(rgb).enhance(bright)
    out = rgb.convert("RGBA")
    out.putalpha(alpha)
    return out


def make_pressed(normal: Image.Image, shift_y: int = 2, bright: float = 0.90) -> Image.Image:
    """Darken slightly and shift down by shift_y pixels so the button depresses on click."""
    dark = adjust_hsv(normal, bright=bright, sat=1.04)
    w, h = dark.size
    canvas = Image.new("RGBA", (w, h), (0, 0, 0, 0))
    canvas.paste(dark.crop((0, 0, w, h - shift_y)), (0, shift_y))
    return canvas


def make_disabled(normal: Image.Image) -> Image.Image:
    desat = adjust_hsv(normal, bright=1.02, sat=0.14)
    arr = np.asarray(desat, dtype=np.float32)
    arr[:, :, 3] *= 0.88
    return Image.fromarray(np.clip(arr, 0, 255).astype(np.uint8), mode="RGBA")


def make_draw_header(emerald_header: Image.Image) -> Image.Image:
    """Desaturate emerald-green pixels into muted jade-slate while keeping antique-gold filigree crisp."""
    arr = np.asarray(emerald_header, dtype=np.float32).copy()
    r, g, b, a = arr[:, :, 0], arr[:, :, 1], arr[:, :, 2], arr[:, :, 3]
    # Gold filigree strokes anti-alias with emerald green, so use a warm yellow-vs-blue check.
    is_gold = (r > 95) & ((r - b) > 26) & (g > b + 20)
    lum = 0.299 * r + 0.587 * g + 0.114 * b
    # Slate jade tint for non-gold background pixels.
    nr = lum * 0.72 + 16.0
    ng = lum * 0.86 + 18.0
    nb = lum * 0.82 + 16.0
    arr[:, :, 0] = np.where(is_gold, r, np.clip(nr, 0, 255))
    arr[:, :, 1] = np.where(is_gold, g, np.clip(ng, 0, 255))
    arr[:, :, 2] = np.where(is_gold, b, np.clip(nb, 0, 255))
    arr[:, :, 3] = a
    return Image.fromarray(arr.astype(np.uint8), mode="RGBA")


def make_input_focus(input_normal: Image.Image, edge_width: int = 5) -> Image.Image:
    """Tint only the thin outer border of input_normal to bright jade-cyan (#38C6D0)."""
    arr = np.asarray(input_normal, dtype=np.float32).copy()
    r, g, b, a = arr[:, :, 0], arr[:, :, 1], arr[:, :, 2], arr[:, :, 3]
    h, w = a.shape
    yy, xx = np.mgrid[0:h, 0:w]
    dist_edge = np.minimum(np.minimum(xx, w - 1 - xx), np.minimum(yy, h - 1 - yy))
    # Border ring is strictly along the thin outer hairline, keeping the interior pure white.
    lum = 0.299 * r + 0.587 * g + 0.114 * b
    border_mask = (a > 24) & (dist_edge < edge_width) & (lum < 250)
    cyan = np.array([56.0, 198.0, 208.0], dtype=np.float32)
    strength = np.clip((252.0 - lum) / 42.0, 0.45, 0.92)
    for c in range(3):
        arr[:, :, c] = np.where(border_mask, arr[:, :, c] * (1.0 - strength) + cyan[c] * strength, arr[:, :, c])
    return Image.fromarray(np.clip(arr, 0, 255).astype(np.uint8), mode="RGBA")


def make_white_row(card_pearl: Image.Image) -> Image.Image:
    """Derive clean white row card matching card_pearl's style with crisp mint rim."""
    return card_pearl.resize((160, 120), Image.Resampling.LANCZOS)


def build_contact_sheet(assets: dict[str, Image.Image], out_path: Path) -> None:
    cols = 4
    cell_w, cell_h = 300, 130
    names = sorted(assets.keys())
    rows = (len(names) + cols - 1) // cols
    sheet = Image.new("RGBA", (cols * cell_w, rows * cell_h), (14, 72, 54, 255))
    draw = ImageDraw.Draw(sheet)
    # Checkerboard to reveal any alpha/fringe issues.
    for y in range(0, sheet.height, 16):
        for x in range(0, sheet.width, 16):
            if ((x // 16) + (y // 16)) % 2 == 0:
                draw.rectangle([x, y, x + 15, y + 15], fill=(18, 86, 65, 255))
    for i, name in enumerate(names):
        im = assets[name]
        cx = (i % cols) * cell_w
        cy = (i // cols) * cell_h
        max_w, max_h = cell_w - 24, cell_h - 36
        scale = min(max_w / im.width, max_h / im.height, 1.0)
        nw, nh = max(1, int(im.width * scale)), max(1, int(im.height * scale))
        thumb = im.resize((nw, nh), Image.Resampling.LANCZOS)
        sheet.alpha_composite(thumb, (cx + (cell_w - nw) // 2, cy + 6 + (max_h - nh) // 2))
        draw.text((cx + 8, cy + cell_h - 22), f"{name} ({im.width}x{im.height})", fill=(240, 250, 244, 255))
    out_path.parent.mkdir(parents=True, exist_ok=True)
    sheet.save(out_path)


def crop_title_logo(src_path: Path, max_width: int = 960, pad: int = 8) -> Image.Image:
    """Key magenta background from title logo, crop tightly with padding, scale to max_width."""
    rgba = chroma_key_magenta(Image.open(src_path))
    arr = np.asarray(rgba)
    ys, xs = np.nonzero(arr[:, :, 3] > 24)
    if ys.size == 0:
        raise RuntimeError(f"Title logo is empty after chroma-keying: {src_path}")
    x0, y0, x1, y1 = int(xs.min()), int(ys.min()), int(xs.max()) + 1, int(ys.max()) + 1
    cropped = rgba.crop((x0, y0, x1, y1))
    scale = min(1.0, (max_width - pad * 2) / cropped.width)
    nw = max(1, int(round(cropped.width * scale)))
    nh = max(1, int(round(cropped.height * scale)))
    resized = cropped.resize((nw, nh), Image.Resampling.LANCZOS)
    canvas = Image.new("RGBA", (nw + pad * 2, nh + pad * 2), (0, 0, 0, 0))
    canvas.paste(resized, (pad, pad))
    return canvas


def process_slim_patch(slim_path: Path) -> dict[str, Image.Image]:
    """Slice 3 vertically stacked slim-border widgets: frosted button, input, mint subcard."""
    rgba = chroma_key_magenta(Image.open(slim_path))
    boxes = find_components(rgba, min_area=5000)
    boxes.sort(key=lambda b: b[1])
    print("Slim patch boxes:", [(b[2] - b[0], b[3] - b[1]) for b in boxes])
    if len(boxes) != 3:
        raise RuntimeError(f"Expected 3 stacked slim widgets, got {len(boxes)}: {boxes}")

    frosted_box, input_box, subcard_box = boxes
    out: dict[str, Image.Image] = {}

    frosted_n = crop_and_resize(rgba, frosted_box, (256, 64))
    frosted_n = smooth_center_h(frosted_n, 48, 208, strength=0.90, feather=16)
    out["btn_frosted_n.png"] = frosted_n
    out["btn_frosted_h.png"] = adjust_hsv(frosted_n, bright=1.12, sat=1.06)
    out["btn_frosted_p.png"] = make_pressed(frosted_n, shift_y=1, bright=0.90)

    input_n = crop_and_resize(rgba, input_box, (240, 56))
    input_n = smooth_center_h(input_n, 40, 200, strength=0.90, feather=14)
    out["input_normal.png"] = input_n
    out["input_focus.png"] = make_input_focus(input_n, edge_width=5)

    subcard = crop_and_resize(rgba, subcard_box, (160, 160))
    subcard = smooth_center_hv(subcard, 16, 16, strength=0.80)
    out["subcard_mint.png"] = subcard

    return out


def save_and_sync(assets: dict[str, Image.Image]) -> None:
    OUT_DIR.mkdir(parents=True, exist_ok=True)
    CLIENT_OUT_DIR.mkdir(parents=True, exist_ok=True)
    for name, im in assets.items():
        dst = OUT_DIR / name
        im.save(dst, format="PNG")
        shutil.copy2(dst, CLIENT_OUT_DIR / name)
    print(f"Wrote {len(assets)} AI UI assets to {OUT_DIR} and synced to {CLIENT_OUT_DIR}")


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("buttons_sheet", type=Path, nargs="?")
    parser.add_argument("panels_sheet", type=Path, nargs="?")
    parser.add_argument("--slim-patch", type=Path, default=None, help="Patch btn_frosted/input/subcard with thin borders")
    parser.add_argument("--title-logo", type=Path, default=None, help="Extract title_logo.png from magenta background")
    parser.add_argument("--preview", type=Path, default=None)
    args = parser.parse_args()

    assets: dict[str, Image.Image] = {}

    if args.buttons_sheet and args.panels_sheet:
        print(f"Keying buttons sheet: {args.buttons_sheet}")
        btn_rgba = chroma_key_magenta(Image.open(args.buttons_sheet))
        btn_boxes = find_components(btn_rgba, min_area=5000)
        btn_rows = sort_by_rows(btn_boxes)
        print("Button rows:", [[(b[2] - b[0], b[3] - b[1]) for b in r] for r in btn_rows])
        if [len(r) for r in btn_rows] != [2, 2, 2]:
            raise RuntimeError(f"Expected 2x3 buttons grid, got row counts {[len(r) for r in btn_rows]}")

        print(f"Keying panels sheet: {args.panels_sheet}")
        pnl_rgba = chroma_key_magenta(Image.open(args.panels_sheet))
        pnl_boxes = find_components(pnl_rgba, min_area=2000)
        pnl_rows = sort_by_rows(pnl_boxes, row_tol=70)
        print("Panel rows:", [[(b[2] - b[0], b[3] - b[1]) for b in r] for r in pnl_rows])

        row_counts = [len(r) for r in pnl_rows]
        if row_counts == [2, 3, 3, 1]:
            header_emerald_box, header_win_box = pnl_rows[0]
            card_pearl_box, subcard_mint_box, row_winner_box = pnl_rows[1]
            tenpai_box, input_box, slider_track_box = pnl_rows[2]
            slider_fill_box = pnl_rows[3][0]
        elif row_counts == [2, 3, 4]:
            header_emerald_box, header_win_box = pnl_rows[0]
            card_pearl_box, subcard_mint_box, row_winner_box = pnl_rows[1]
            tenpai_box, input_box = pnl_rows[2][0], pnl_rows[2][1]
            sliders = sorted(pnl_rows[2][2:], key=lambda b: b[1])
            slider_track_box, slider_fill_box = sliders[0], sliders[1]
        else:
            raise RuntimeError(f"Unexpected panel row counts {row_counts}: {pnl_rows}")

        btn_map = {
            "gold": btn_rows[0][0],
            "emerald": btn_rows[0][1],
            "coral": btn_rows[1][0],
            "pearl": btn_rows[1][1],
            "frosted": btn_rows[2][0],
        }
        for key, box in btn_map.items():
            normal = crop_and_resize(btn_rgba, box, (256, 72))
            if key != "frosted":
                normal = smooth_center_h(normal, 72, 184, strength=0.88, feather=20)
            assets[f"btn_{key}_n.png"] = normal
            if key == "pearl":
                assets[f"btn_{key}_h.png"] = adjust_hsv(normal, bright=1.04, sat=1.06)
            else:
                assets[f"btn_{key}_h.png"] = adjust_hsv(normal, bright=1.10, sat=1.06)
            assets[f"btn_{key}_p.png"] = make_pressed(normal, shift_y=2, bright=0.90)
        assets["btn_disabled.png"] = make_disabled(assets["btn_emerald_n.png"])

        assets["ribbon_hu.png"] = crop_and_resize(btn_rgba, btn_rows[2][1], (160, 64))

        h_em = crop_and_resize(pnl_rgba, header_emerald_box, (400, 96))
        h_em = smooth_center_h(h_em, 110, 290, strength=0.90, feather=24)
        h_win = crop_and_resize(pnl_rgba, header_win_box, (400, 96))
        h_win = smooth_center_h(h_win, 110, 290, strength=0.90, feather=24)
        assets["header_emerald_filigree.png"] = h_em
        assets["header_win_filigree.png"] = h_win
        assets["header_draw_filigree.png"] = make_draw_header(h_em)

        card_pearl = crop_and_resize(pnl_rgba, card_pearl_box, (256, 256))
        card_pearl = smooth_center_hv(card_pearl, 32, 32, strength=0.70)
        assets["card_pearl.png"] = card_pearl

        subcard_mint = crop_and_resize(pnl_rgba, subcard_mint_box, (160, 160))
        subcard_mint = smooth_center_hv(subcard_mint, 28, 28, strength=0.70)
        assets["subcard_mint.png"] = subcard_mint

        assets["row_white.png"] = make_white_row(card_pearl)

        row_winner = crop_and_resize(pnl_rgba, row_winner_box, (160, 120))
        row_winner = smooth_center_hv(row_winner, 26, 26, strength=0.65)
        assets["row_winner.png"] = row_winner

        tenpai = crop_and_resize(pnl_rgba, tenpai_box, (160, 160))
        tenpai = smooth_center_hv(tenpai, 30, 30, strength=0.55)
        assets["tenpai_card.png"] = tenpai

        input_n = crop_and_resize(pnl_rgba, input_box, (180, 64))
        input_n = smooth_center_h(input_n, 48, 132, strength=0.80, feather=14)
        assets["input_normal.png"] = input_n
        assets["input_focus.png"] = make_input_focus(input_n, edge_width=14)

        s_track = crop_and_resize(pnl_rgba, slider_track_box, (128, 24))
        s_track = smooth_center_h(s_track, 32, 96, strength=0.85, feather=10)
        assets["slider_track.png"] = s_track

        s_fill = crop_and_resize(pnl_rgba, slider_fill_box, (128, 24))
        s_fill = smooth_center_h(s_fill, 32, 96, strength=0.85, feather=10)
        assets["slider_fill.png"] = s_fill

        for icon in ("icon_play.png", "icon_lan.png", "icon_replay.png"):
            src_icon = OUT_DIR / icon
            if src_icon.exists():
                CLIENT_OUT_DIR.mkdir(parents=True, exist_ok=True)
                shutil.copy2(src_icon, CLIENT_OUT_DIR / icon)

    if args.slim_patch:
        print(f"Keying slim patch sheet: {args.slim_patch}")
        assets.update(process_slim_patch(args.slim_patch))

    if args.title_logo:
        print(f"Keying title logo: {args.title_logo}")
        assets["title_logo.png"] = crop_title_logo(args.title_logo, max_width=960, pad=8)

    if not assets:
        parser.error("Provide buttons_sheet + panels_sheet, --slim-patch, and/or --title-logo")

    save_and_sync(assets)

    if args.preview:
        build_contact_sheet(assets, args.preview)
        print(f"Saved preview contact sheet to {args.preview}")


if __name__ == "__main__":
    main()
