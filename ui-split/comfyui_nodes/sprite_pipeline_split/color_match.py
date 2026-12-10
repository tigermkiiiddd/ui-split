"""颜色匹配：1:1 纯 NumPy 复刻 ModelScopeColorMatch.cs（原 GH_CropRestore.匹配裁剪颜色）。

先排除明显重绘/内容变化区域，再从轻微偏色的同位置像素经 6 轮 Tukey biweight IRLS
估算 RGB 三通道统一线性校色参数（gain ∈ [0.9, 1.1]，offset ∈ [-24/255, 24/255]）。
"""

from __future__ import annotations

import numpy as np
from numpy.lib.stride_tricks import sliding_window_view

_MAX_CHANNEL_DIFF = 24.0 / 255.0
_MAX_GRAY_DIFF = 18.0 / 255.0
_STRUCT_SIGMA, _STRUCT_SCALE = 1.5, 0.02
_MIN_MAD_SCALE, _TUKEY_C, _GAIN_REG = 0.004, 4.685, 1e-4
_MIN_GAIN, _MAX_GAIN, _MAX_OFFSET = 0.9, 1.1, 24.0 / 255.0
_STABLE_RESIDUAL_LIMIT, _CUTOUT_ALPHA_THRESHOLD = 0.035, 200
_INV_255 = np.float32(1.0 / 255.0)
_LUMA_W = np.array([0.299, 0.587, 0.114], dtype=np.float32)


def color_match_crop(
    gen_rgb: np.ndarray,
    ref_rgb: np.ndarray,
    strength: float,
    edit_mask_crop: np.ndarray | None = None,
) -> np.ndarray:
    """移除链贴回颜色匹配：全图取样估色并校正整块 RGB，返回新的 (H, W, 3) uint8。

    对齐 C# `ModelScopeColorMatch.MatchCropColor`：忽略 `edit_mask_crop`，依靠高频结构权重 +
    通道/灰度差阈值 + 3×3 腐蚀 + Tukey IRLS 排除重绘区；`strength <= 0` 或估色不稳时返回原图副本。
    """
    _ = edit_mask_crop
    if gen_rgb.ndim != 3 or gen_rgb.shape[2] != 3 or ref_rgb.ndim != 3 or ref_rgb.shape[2] != 3:
        raise ValueError(f"gen_rgb {gen_rgb.shape} 与 ref_rgb {ref_rgb.shape} 必须为 (H, W, 3)")
    if gen_rgb.shape[:2] != ref_rgb.shape[:2]:
        raise ValueError(f"gen_rgb {gen_rgb.shape[:2]} 与 ref_rgb {ref_rgb.shape[:2]} 尺寸不一致")
    if strength <= 0 or min(gen_rgb.shape[:2]) == 0:
        return np.array(gen_rgb, dtype=np.uint8, copy=True)

    work_w, work_h = _work_size(gen_rgb.shape[1], gen_rgb.shape[0])
    est = _estimate_affine(
        _resize_area(gen_rgb, work_h, work_w) * _INV_255,
        _resize_area(ref_rgb, work_h, work_w) * _INV_255,
        sample_mask=None,
    )
    if est is None:
        return np.array(gen_rgb, dtype=np.uint8, copy=True)
    return _apply_affine(gen_rgb, est[0], est[1], strength, alpha=None)


def color_match_cutout(cutout_rgba: np.ndarray, ref_rgb: np.ndarray, strength: float) -> np.ndarray:
    """抠图链颜色匹配：在 alpha >= 200 的不透明前景取样估色，应用到全分辨率前景 RGB。

    对齐 C# `ModelScopeColorMatch.MatchCutoutColor`：允许 `cutout_rgba` 与 `ref_rgb` 尺寸不同
    （各自面积降采样到 `ref_rgb` 对应工作尺寸）；完整保留原 Alpha 通道且不改动 `alpha == 0` 处 RGB。
    """
    if cutout_rgba.ndim != 3 or cutout_rgba.shape[2] != 4:
        raise ValueError(f"cutout_rgba 必须为 (H, W, 4)，当前为 {cutout_rgba.shape}")
    if ref_rgb.ndim != 3 or ref_rgb.shape[2] != 3:
        raise ValueError(f"ref_rgb 必须为 (H, W, 3)，当前为 {ref_rgb.shape}")
    if strength <= 0 or min(*cutout_rgba.shape[:2], *ref_rgb.shape[:2]) == 0:
        return np.array(cutout_rgba, dtype=np.uint8, copy=True)

    work_w, work_h = _work_size(ref_rgb.shape[1], ref_rgb.shape[0])
    cutout_work = _resize_area(cutout_rgba, work_h, work_w)
    est = _estimate_affine(
        cutout_work[:, :, :3] * _INV_255,
        _resize_area(ref_rgb, work_h, work_w) * _INV_255,
        sample_mask=np.rint(cutout_work[:, :, 3]) >= _CUTOUT_ALPHA_THRESHOLD,
    )
    if est is None:
        return np.array(cutout_rgba, dtype=np.uint8, copy=True)
    out = np.array(cutout_rgba, dtype=np.uint8, copy=True)
    out[:, :, :3] = _apply_affine(out[:, :, :3], est[0], est[1], strength, alpha=out[:, :, 3])
    return out


def _work_size(w: int, h: int) -> tuple[int, int]:
    scale = min(1.0, 256.0 / max(w, h))
    return max(1, int(round(w * scale))), max(1, int(round(h * scale)))


def _area_matrix(src_len: int, dst_len: int) -> np.ndarray:
    scale = src_len / dst_len
    j = np.arange(dst_len, dtype=np.float64)[:, None]
    i = np.arange(src_len, dtype=np.float64)[None, :]
    w = np.maximum(0.0, np.minimum(i + 1.0, (j + 1.0) * scale) - np.maximum(i, j * scale))
    return (w / w.sum(axis=1, keepdims=True)).astype(np.float32)


def _resize_area(arr: np.ndarray, out_h: int, out_w: int) -> np.ndarray:
    src_h, src_w, c = arr.shape
    res = arr.astype(np.float32, copy=False)
    if src_h != out_h:
        res = (_area_matrix(src_h, out_h) @ res.reshape(src_h, -1)).reshape(out_h, src_w, c)
    if src_w != out_w:
        res = _area_matrix(src_w, out_w) @ res
    return res


def _gaussian_blur(src: np.ndarray, sigma: float) -> np.ndarray:
    r = max(1, int(np.ceil(sigma * 3.0)))
    x = np.arange(-r, r + 1, dtype=np.float32)
    k = np.exp(-(x * x) / np.float32(2.0 * sigma * sigma))
    k /= k.sum()
    tmp = sliding_window_view(np.pad(src, ((0, 0), (r, r)), mode="reflect"), 2 * r + 1, axis=1) @ k
    return (sliding_window_view(np.pad(tmp, ((r, r), (0, 0)), mode="reflect"), 2 * r + 1, axis=0) @ k).astype(np.float32)


def _erode_3x3(mask: np.ndarray) -> np.ndarray:
    p = np.pad(mask, 1, mode="edge")
    return (
        p[:-2, :-2] & p[:-2, 1:-1] & p[:-2, 2:]
        & p[1:-1, :-2] & p[1:-1, 1:-1] & p[1:-1, 2:]
        & p[2:, :-2] & p[2:, 1:-1] & p[2:, 2:]
    )


def _estimate_affine(
    src_rgb: np.ndarray, dst_rgb: np.ndarray, sample_mask: np.ndarray | None
) -> tuple[np.ndarray, np.ndarray] | None:
    src_gray = (src_rgb @ _LUMA_W).astype(np.float32)
    dst_gray = (dst_rgb @ _LUMA_W).astype(np.float32)
    diff = ((src_gray - _gaussian_blur(src_gray, _STRUCT_SIGMA)) - (dst_gray - _gaussian_blur(dst_gray, _STRUCT_SIGMA))) / np.float32(_STRUCT_SCALE)
    struct_w = np.float32(1.0) / (np.float32(1.0) + diff * diff)

    max_c = np.max(np.abs(dst_rgb - src_rgb), axis=2)
    cand = (max_c <= _MAX_CHANNEL_DIFF) & (np.abs(dst_gray - src_gray) <= _MAX_GRAY_DIFF) & (struct_w > 0.8)
    if sample_mask is not None:
        cand &= sample_mask
        base_count = int(np.count_nonzero(sample_mask))
    else:
        base_count = src_rgb.shape[0] * src_rgb.shape[1]

    eroded = _erode_3x3(cand)
    m = int(np.count_nonzero(eroded))
    min_samples = max(16.0, base_count * 0.05)
    if m < min_samples:
        return None

    s, t = src_rgb[eroded].astype(np.float64), dst_rgb[eroded].astype(np.float64)
    ws = struct_w[eroded].astype(np.float64)
    gain, offset = np.ones(3, dtype=np.float64), np.median(t - s, axis=0)
    min_weight_sum = max(16.0, m * 0.1)

    for _ in range(6):
        res = t - (s * gain + offset)
        abs_dev = np.abs(res - np.median(res, axis=0))
        scale = np.maximum(np.median(abs_dev, axis=0) * 1.4826, _MIN_MAD_SCALE)
        u = np.maximum(0.0, 1.0 - np.max(abs_dev / (_TUKEY_C * scale), axis=1) ** 2)
        weights = (u * u) * ws
        w_sum = float(weights.sum())
        if w_sum < min_weight_sum:
            return None
        wn = weights / w_sum
        ms, mt = wn @ s, wn @ t
        ds = s - ms
        gain = np.clip((wn @ (ds * (t - mt)) + _GAIN_REG) / (wn @ (ds * ds) + _GAIN_REG), _MIN_GAIN, _MAX_GAIN)
        offset = np.clip(mt - ms * gain, -_MAX_OFFSET, _MAX_OFFSET)

    final_err = np.max(np.abs(t - (s * gain + offset)), axis=1)
    if int(np.count_nonzero((ws > 0.5) & (final_err < _STABLE_RESIDUAL_LIMIT))) < max(min_samples, m * 0.6):
        return None
    return gain, offset


def _apply_affine(rgb: np.ndarray, gain: np.ndarray, offset: np.ndarray, strength: float, alpha: np.ndarray | None) -> np.ndarray:
    s = float(np.clip(strength, 0.0, 1.0))
    g, o = (1.0 + (gain - 1.0) * s).astype(np.float32), (offset * s).astype(np.float32)
    out = np.rint(np.clip(rgb.astype(np.float32) * (_INV_255 * g) + o, 0.0, 1.0) * np.float32(255.0)).astype(np.uint8)
    if alpha is not None:
        transparent = alpha == 0
        if np.any(transparent):
            out[transparent] = rgb[transparent]
    return out
