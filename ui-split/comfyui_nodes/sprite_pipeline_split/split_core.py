# -*- coding: utf-8 -*-
"""Sprite Pipeline UI 拆图纯图像处理内核（1:1 复刻 ModelScopeSplit.cs，零 torch/cv2/scipy）。"""
from __future__ import annotations

from bisect import bisect_right
from collections import deque
import numpy as np
from PIL import Image

try:
    from .color_match import color_match_crop, color_match_cutout
except ImportError:  # pragma: no cover - 直接把目录加入 sys.path 时的兼容导入
    from color_match import color_match_crop, color_match_cutout  # type: ignore[no-redef]

GREEN_OPACITY, EDGE_BLOB_MAX_RADIUS, MASK_EXPAND_RATIO_DEFAULT = 0.4, 6, 1.2
SAMPLE_MIN_EDGE, SAMPLE_ALIGN, SAMPLE_MIN_DIM, MASK_THRESHOLD = 768, 32, 64, 128
_RESAMPLE_LANCZOS = getattr(getattr(Image, "Resampling", Image), "LANCZOS")

__all__ = [
    "GREEN_OPACITY", "EDGE_BLOB_MAX_RADIUS", "MASK_EXPAND_RATIO_DEFAULT",
    "color_match_crop", "color_match_cutout", "edit_mask_of", "expand_mask",
    "sample_size", "prepare_crop", "feather_mask", "finish_remove", "finish_cutout",
]


def _check_crop_box(crop_box: tuple[int, int, int, int], img_w: int, img_h: int) -> tuple[int, int, int, int]:
    cx, cy, cw, ch = (int(v) for v in crop_box)
    if cw <= 0 or ch <= 0 or cx < 0 or cy < 0 or cx + cw > img_w or cy + ch > img_h:
        raise ValueError(f"裁剪框 {crop_box!r} 无效或超出图像范围 {img_w}x{img_h}")
    return cx, cy, cw, ch


def _fill_mask_holes_in_bbox(sub: np.ndarray) -> np.ndarray:
    """拆层框局部 4 连通水平游程洪泛：填充完全被编辑区包围的孔洞。"""
    bh, bw = sub.shape
    if bh <= 2 or bw <= 2:
        return sub
    padded = np.zeros((bh, bw + 2), dtype=np.int8)
    padded[:, 1:-1] = ~sub
    diff = np.diff(padded, axis=1)
    sy, sx = np.nonzero(diff == 1)
    if sy.size == 0:
        return sub
    _, ex = np.nonzero(diff == -1)
    starts, ends = [[] for _ in range(bh)], [[] for _ in range(bh)]
    for y, x0, x1 in zip(sy.tolist(), sx.tolist(), ex.tolist()):
        starts[y].append(x0); ends[y].append(x1)
    vis = [[False] * len(s) for s in starts]
    q: deque[tuple[int, int]] = deque()
    for y in range(bh):
        y_edge = y in (0, bh - 1)
        for i, (x0, x1) in enumerate(zip(starts[y], ends[y])):
            if y_edge or x0 == 0 or x1 == bw:
                vis[y][i] = True; q.append((y, i))
    while q:
        y, i = q.popleft()
        x0, x1 = starts[y][i], ends[y][i]
        for ny in (y - 1, y + 1):
            if 0 <= ny < bh and ends[ny]:
                ns, nv = starts[ny], vis[ny]
                j, n = bisect_right(ends[ny], x0), len(ns)
                while j < n and ns[j] < x1:
                    if not nv[j]:
                        nv[j] = True; q.append((ny, j))
                    j += 1
    filled = np.ones((bh, bw), dtype=np.bool_)
    for y in range(bh):
        for x0, x1, v in zip(starts[y], ends[y], vis[y]):
            if v: filled[y, x0:x1] = False
    return filled


def edit_mask_of(mask_f32: np.ndarray, mask_fill: bool = True) -> tuple[tuple[int, int, int, int], np.ndarray]:
    """把 (H,W) 遮罩规范化为二值 uint8 (0/255)，可选孔洞填充，返回 (拆层框, 编辑遮罩)。"""
    arr = np.asarray(mask_f32)
    if arr.ndim != 2 or arr.size == 0:
        raise ValueError(f"mask 必须是非空二维数组 (H,W)，收到 shape={arr.shape!r}")
    edit = arr.copy() if arr.dtype == np.bool_ else (arr >= MASK_THRESHOLD if arr.dtype == np.uint8 else arr.astype(np.float32, copy=False) >= 0.5)
    ys, xs = np.nonzero(edit)
    if ys.size == 0:
        raise ValueError("mask 中没有任何编辑区域（全空遮罩）")
    y0, y1, x0, x1 = int(ys[0]), int(ys[-1]), int(xs.min()), int(xs.max())
    if mask_fill:
        edit[y0 : y1 + 1, x0 : x1 + 1] = _fill_mask_holes_in_bbox(edit[y0 : y1 + 1, x0 : x1 + 1])
    return (x0, y0, x1 - x0 + 1, y1 - y0 + 1), np.ascontiguousarray(np.where(edit, np.uint8(255), np.uint8(0)))


def expand_mask(bbox: tuple[int, int, int, int], img_w: int, img_h: int, ratio: float = 1.2) -> tuple[int, int, int, int]:
    """拆层框四边外扩 trunc(短边 * (ratio - 1)) 并钳入 [0, img_w] x [0, img_h]。"""
    bx, by, bw, bh = (int(v) for v in bbox)
    e = max(0, int(min(bw, bh) * (float(ratio) - 1.0)))
    top, bottom = min(e, by), min(e, img_h - (by + bh - 1) - 1)
    left, right = min(e, bx), min(e, img_w - (bx + bw - 1) - 1)
    return (bx - left, by - top, bw + left + right, bh + top + bottom)


def sample_size(w: int, h: int, max_sample_edge: int = 2048) -> tuple[int, int]:
    """计算 32 对齐采样尺寸：长边 < 768 等比放大到 768，上限由 max_sample_edge 封顶。"""
    long_edge = max(int(w), int(h))
    if long_edge <= 0:
        raise ValueError("遮罩区尺寸为空")
    cap = int(max_sample_edge) if max_sample_edge and max_sample_edge > 0 else 2048
    max_aligned = max(SAMPLE_MIN_DIM, (cap // SAMPLE_ALIGN) * SAMPLE_ALIGN)
    factor = min(SAMPLE_MIN_EDGE / float(long_edge) if long_edge < SAMPLE_MIN_EDGE else 1.0, cap / float(long_edge))
    snap = lambda v: max(SAMPLE_MIN_DIM, min(max_aligned, int(round(v * factor / SAMPLE_ALIGN)) * SAMPLE_ALIGN))
    return snap(int(w)), snap(int(h))


def _splitmix32(v: np.ndarray) -> np.ndarray:
    with np.errstate(over="ignore"):
        v = (v ^ (v >> np.uint32(16))) * np.uint32(0x21F0AAAD)
        v = (v ^ (v >> np.uint32(15))) * np.uint32(0x735A2D97)
        return v ^ (v >> np.uint32(15))

def _dye_mask_in_crop(edit_mask_u8: np.ndarray, crop_box: tuple[int, int, int, int], max_radius: int) -> np.ndarray:
    """沿原染区边界按 SplitMix32 稀疏向外撒实心圆盘（只加不挖，保留裁剪区 1px 外框）。"""
    cx, cy, cw, ch = crop_box
    src_h, src_w = edit_mask_u8.shape[:2]
    dye_src = np.asarray(edit_mask_u8) >= MASK_THRESHOLD
    table = dye_src[cy : cy + ch, cx : cx + cw].copy()
    if max_radius <= 0 or cw <= 2 or ch <= 2:
        return table
    eff_r = min(max_radius, max(1, min(cw, ch) // 6))
    pad = np.zeros((ch + 2, cw + 2), dtype=np.bool_)
    sy0, sy1, sx0, sx1 = max(0, cy - 1), min(src_h, cy + ch + 1), max(0, cx - 1), min(src_w, cx + cw + 1)
    pad[sy0 - cy + 1 : sy1 - cy + 1, sx0 - cx + 1 : sx1 - cx + 1] = dye_src[sy0:sy1, sx0:sx1]
    interior = pad[:-2, :-2] & pad[:-2, 1:-1] & pad[:-2, 2:] & pad[1:-1, :-2] & pad[1:-1, 1:-1] & pad[1:-1, 2:] & pad[2:, :-2] & pad[2:, 1:-1] & pad[2:, 2:]
    ely, elx = np.nonzero(table & ~interior)
    if ely.size == 0:
        return table
    with np.errstate(over="ignore"):
        z = _splitmix32(((ely.astype(np.uint32) + np.uint32(cy)) * np.uint32(src_w) + (elx.astype(np.uint32) + np.uint32(cx))) * np.uint32(2654435761))
    keep = (z & np.uint32(15)) < np.uint32(3)
    if not np.any(keep):
        return table
    radii = (1 + (((_splitmix32(z[keep]) & np.uint32(15)) * np.uint32(eff_r)) // np.uint32(16))).astype(np.int32)
    sly, slx = ely[keep], elx[keep]
    for r in range(1, eff_r + 1):
        pts = radii == r
        if np.any(pts):
            ply, plx = sly[pts], slx[pts]
            for dy in range(-r, r + 1):
                for dx in range(-r, r + 1):
                    if dx * dx + dy * dy <= r * r:
                        ty, tx = ply + dy, plx + dx
                        ok = (ty > 0) & (ty < ch - 1) & (tx > 0) & (tx < cw - 1)
                        table[ty[ok], tx[ok]] = True
    return table

def _resize_rgb(rgb_u8: np.ndarray, out_w: int, out_h: int) -> np.ndarray:
    arr = np.ascontiguousarray(rgb_u8, dtype=np.uint8)
    return arr if arr.shape[:2] == (out_h, out_w) else np.ascontiguousarray(np.asarray(Image.fromarray(arr, mode="RGB").resize((out_w, out_h), _RESAMPLE_LANCZOS)), dtype=np.uint8)


def prepare_crop(src_rgb_u8: np.ndarray, edit_mask_u8: np.ndarray, crop_box: tuple[int, int, int, int], dye_green: bool = False, max_sample_edge: int = 2048) -> np.ndarray:
    """按裁剪框裁出源图，移除链可选 40% 绿幕染色（含边缘圆盘扰动），缩放到 32 对齐采样尺寸。"""
    src_h, src_w = src_rgb_u8.shape[:2]
    cx, cy, cw, ch = _check_crop_box(crop_box, src_w, src_h)
    crop = np.array(src_rgb_u8[cy : cy + ch, cx : cx + cw, :3], dtype=np.uint8, copy=True)
    if dye_green:
        if edit_mask_u8.shape[:2] != (src_h, src_w):
            raise ValueError(f"edit_mask 尺寸 {edit_mask_u8.shape[:2]} 与源图尺寸 {(src_h, src_w)} 不一致")
        dye_mask = _dye_mask_in_crop(edit_mask_u8, (cx, cy, cw, ch), EDGE_BLOB_MAX_RADIUS)
        if np.any(dye_mask):
            a = np.float32(GREEN_OPACITY)
            green = np.array([0.0, 255.0, 0.0], dtype=np.float32) * a
            crop[dye_mask] = np.clip(np.rint(crop[dye_mask].astype(np.float32) * (np.float32(1.0) - a) + green), 0.0, 255.0).astype(np.uint8)
    sw, sh = sample_size(cw, ch, max_sample_edge)
    return _resize_rgb(crop, sw, sh)


def _dilate_square(mask_bool: np.ndarray, r: int) -> np.ndarray:
    if r <= 0:
        return mask_bool
    h, w = mask_bool.shape
    cs_x, cs_y = np.zeros((h, w + 1), dtype=np.int32), np.zeros((h + 1, w), dtype=np.int32)
    np.cumsum(mask_bool, axis=1, out=cs_x[:, 1:])
    ix, iy = np.arange(w), np.arange(h)
    np.cumsum((cs_x[:, np.minimum(w, ix + r + 1)] - cs_x[:, np.maximum(0, ix - r)]) > 0, axis=0, out=cs_y[1:, :])
    return (cs_y[np.minimum(h, iy + r + 1), :] - cs_y[np.maximum(0, iy - r), :]) > 0


def _box_blur(arr: np.ndarray, r: int, zl: bool, zr: bool, zt: bool, zb: bool) -> np.ndarray:
    if r <= 0:
        return arr.astype(np.float32, copy=True)
    h, w, win = arr.shape[0], arr.shape[1], float(2 * r + 1)
    src = arr.astype(np.float64, copy=False)
    lp = np.zeros((h, r), dtype=np.float64) if zl else np.broadcast_to(src[:, :1], (h, r))
    rp = np.zeros((h, r), dtype=np.float64) if zr else np.broadcast_to(src[:, -1:], (h, r))
    cs_x = np.zeros((h, w + 2 * r + 1), dtype=np.float64)
    np.cumsum(np.concatenate([lp, src, rp], axis=1), axis=1, out=cs_x[:, 1:])
    tmp = (cs_x[:, 2 * r + 1 :] - cs_x[:, :w]) / win
    tp = np.zeros((r, w), dtype=np.float64) if zt else np.broadcast_to(tmp[:1, :], (r, w))
    bp = np.zeros((r, w), dtype=np.float64) if zb else np.broadcast_to(tmp[-1:, :], (r, w))
    cs_y = np.zeros((h + 2 * r + 1, w), dtype=np.float64)
    np.cumsum(np.concatenate([tp, tmp, bp], axis=0), axis=0, out=cs_y[1:, :])
    return ((cs_y[2 * r + 1 :, :] - cs_y[:h, :]) / win).astype(np.float32)


def feather_mask(edit_mask_u8: np.ndarray, crop_box: tuple[int, int, int, int], img_w: int, img_h: int, expand_pct: float = 4.0, feather_pct: float = 5.0) -> np.ndarray:
    """生成贴回羽化遮罩 (ch,cw) float32 0..1：方形膨胀 → 边界感知盒式模糊 → 内侧裁图边淡出到 0。"""
    cx, cy, cw, ch = _check_crop_box(crop_box, img_w, img_h)
    sub = np.asarray(edit_mask_u8[cy : cy + ch, cx : cx + cw]) >= MASK_THRESHOLD
    short = min(cw, ch)
    exp_px = max(1, int(round(short * float(expand_pct) / 100.0))) if expand_pct > 0.0 else 0
    fea_px = max(1, int(round(short * float(feather_pct) / 100.0))) if feather_pct > 0.0 else 0
    il, ir, it, ib = cx > 0, (cx + cw) < img_w, cy > 0, (cy + ch) < img_h
    blurred = _box_blur(_dilate_square(sub, exp_px).astype(np.float32), fea_px, il, ir, it, ib)
    span = float(max(1, fea_px))
    fy, fx = np.ones(ch, dtype=np.float32), np.ones(cw, dtype=np.float32)
    if it: fy = np.minimum(fy, np.arange(ch, dtype=np.float32) / span)
    if ib: fy = np.minimum(fy, np.arange(ch - 1, -1, -1, dtype=np.float32) / span)
    if il: fx = np.minimum(fx, np.arange(cw, dtype=np.float32) / span)
    if ir: fx = np.minimum(fx, np.arange(cw - 1, -1, -1, dtype=np.float32) / span)
    return np.ascontiguousarray(np.clip(blurred * np.minimum(fy[:, None], fx[None, :]), 0.0, 1.0), dtype=np.float32)


def finish_remove(gen_rgb_u8: np.ndarray, src_rgb_u8: np.ndarray, edit_mask_u8: np.ndarray, crop_box: tuple[int, int, int, int], color_restore: float = 1.0, expand_pct: float = 4.0, feather_pct: float = 5.0) -> np.ndarray:
    """移除链收尾：生成图缩回裁剪框 → 可选色彩还原 → 羽化贴回原图副本（不改入参，框外零改动）。"""
    img_h, img_w = src_rgb_u8.shape[:2]
    cx, cy, cw, ch = _check_crop_box(crop_box, img_w, img_h)
    patch = _resize_rgb(gen_rgb_u8[:, :, :3], cw, ch).copy()
    strength = min(1.0, max(0.0, float(color_restore)))
    if strength > 0.0:
        matched = color_match_crop(patch, np.ascontiguousarray(src_rgb_u8[cy : cy + ch, cx : cx + cw, :3], dtype=np.uint8), strength)
        if isinstance(matched, np.ndarray):
            patch = np.ascontiguousarray(matched[:, :, :3], dtype=np.uint8)
    alpha = feather_mask(edit_mask_u8, (cx, cy, cw, ch), img_w, img_h, expand_pct=expand_pct, feather_pct=feather_pct)
    out = np.array(src_rgb_u8[:, :, :3], dtype=np.uint8, copy=True)
    roi = out[cy : cy + ch, cx : cx + cw]
    active = alpha > 0.0
    if np.any(active):
        a = alpha[active, None]
        roi[active] = np.clip(np.rint(roi[active].astype(np.float32) * (np.float32(1.0) - a) + patch[active].astype(np.float32) * a), 0.0, 255.0).astype(np.uint8)
    return out


def finish_cutout(gen_rgba_u8: np.ndarray, src_rgb_u8: np.ndarray, crop_box: tuple[int, int, int, int], color_restore: float = 0.0) -> np.ndarray:
    """抠图链收尾：强制校验 4 通道 RGBA 与非全不透明 alpha，可选前景色彩匹配并逐位保留 alpha。"""
    arr = np.asarray(gen_rgba_u8)
    if arr.ndim != 3 or arr.shape[2] != 4 or arr.shape[0] == 0 or arr.shape[1] == 0:
        raise ValueError(f"抠图链产物必须是非空 4 通道 RGBA（绝不回退颜色键控），收到 shape={arr.shape!r}")
    out = np.array(arr, dtype=np.uint8, copy=True)
    orig_alpha = out[:, :, 3].copy()
    if int(orig_alpha.min()) >= 255:
        raise ValueError("抠图链产物全不透明（alpha 极值 255）——本次生成没有透明背景，按失败处理绝不静默入库")
    strength = min(1.0, max(0.0, float(color_restore)))
    if strength > 0.0:
        img_h, img_w = src_rgb_u8.shape[:2]
        cx, cy, cw, ch = _check_crop_box(crop_box, img_w, img_h)
        matched = color_match_cutout(out, np.ascontiguousarray(src_rgb_u8[cy : cy + ch, cx : cx + cw, :3], dtype=np.uint8), strength)
        if isinstance(matched, np.ndarray):
            out = np.array(matched, dtype=np.uint8, copy=True)
        out[:, :, 3] = orig_alpha
    return out
