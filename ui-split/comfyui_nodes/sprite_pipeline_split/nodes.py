# -*- coding: utf-8 -*-
"""Sprite Pipeline UI 拆图本地 ComfyUI 节点封装。

提供三个节点：
- ``SpriteSplitPrepare``：遮罩填孔、外扩裁剪框、可选绿幕染色并对齐采样尺寸；
- ``SpriteSplitFinishRemove``：移除链生成图缩回裁剪框、色彩还原并羽化贴回原图；
- ``SpriteSplitFinishCutout``：抠图链 RGBA 校验与可选前景色彩还原（完整保留 4 通道）。

兼容 ComfyUI 运行态 ``torch.Tensor``（``[B, H, W, C] float32 0..1``）与无 torch 的
纯 ``numpy.ndarray`` 离线单测环境。
"""

from __future__ import annotations

import json
from typing import Any

import numpy as np

try:
    import torch
except ImportError:  # pragma: no cover - 离线单测允许无 torch 环境
    torch = None

try:
    from . import split_core
except ImportError:  # pragma: no cover - 直接把目录加入 sys.path 时的兼容导入
    import split_core  # type: ignore[no-redef]


def _is_torch_tensor(value: Any) -> bool:
    return torch is not None and isinstance(value, torch.Tensor)


def _to_numpy(value: Any) -> np.ndarray:
    if _is_torch_tensor(value):
        return value.detach().cpu().numpy()
    return np.asarray(value)


def _image_to_u8(image: Any, *, allow_rgba: bool = False) -> tuple[np.ndarray, bool]:
    """把 ComfyUI IMAGE（[B,H,W,C] float32 0..1）或 numpy 数组转为 (H,W,3|4) uint8。"""
    is_torch = _is_torch_tensor(image)
    arr = _to_numpy(image)
    if arr.ndim == 4:
        if arr.shape[0] < 1:
            raise ValueError(f"IMAGE batch 为空：shape={arr.shape!r}")
        arr = arr[0]
    elif arr.ndim != 3:
        raise ValueError(f"IMAGE 必须是 3 维或 4 维，收到 shape={arr.shape!r}")

    channels = arr.shape[2]
    if channels < 3:
        raise ValueError(f"IMAGE 至少需要 3 通道，收到 shape={arr.shape!r}")

    if allow_rgba:
        arr = arr[:, :, :4] if channels >= 4 else arr[:, :, :3]
    else:
        arr = arr[:, :, :3]

    if arr.dtype == np.uint8:
        img_u8 = np.ascontiguousarray(arr, dtype=np.uint8)
    else:
        img_u8 = np.ascontiguousarray(
            np.rint(np.clip(arr.astype(np.float32), 0.0, 1.0) * 255.0).astype(np.uint8)
        )
    return img_u8, is_torch


def _mask_to_f32(mask: Any) -> np.ndarray:
    """把 ComfyUI MASK（[B,H,W] 或 [H,W] float32 0..1）或 numpy 数组转为 (H,W) float32 0..1。"""
    arr = _to_numpy(mask)
    if arr.ndim == 4:
        if arr.shape[0] < 1:
            raise ValueError(f"MASK batch 为空：shape={arr.shape!r}")
        arr = arr[0]
    if arr.ndim == 3:
        if arr.shape[0] < 1:
            raise ValueError(f"MASK batch 为空：shape={arr.shape!r}")
        arr = arr[:, :, 0] if arr.shape[-1] == 1 else arr[0]
    if arr.ndim != 2:
        raise ValueError(f"MASK 必须是 2 维或 3 维，收到 shape={arr.shape!r}")

    if arr.dtype == np.uint8:
        mask_f32 = arr.astype(np.float32) / 255.0
    else:
        mask_f32 = arr.astype(np.float32)
    return np.ascontiguousarray(np.clip(mask_f32, 0.0, 1.0), dtype=np.float32)


def _u8_to_image(img_u8: np.ndarray, *, prefer_torch: bool) -> Any:
    """把 (H,W,C) uint8 转回 [1,H,W,C] float32 0..1（按输入类型返回 torch.Tensor 或 ndarray）。"""
    arr = np.ascontiguousarray(img_u8, dtype=np.uint8)
    if arr.ndim != 3:
        raise ValueError(f"输出图像必须是 3 维 (H,W,C)，收到 shape={arr.shape!r}")
    out = np.ascontiguousarray((arr.astype(np.float32) / 255.0)[None, ...], dtype=np.float32)
    if prefer_torch and torch is not None:
        return torch.from_numpy(out)
    return out


def _require_split_context(split_context: Any, *, need_edit_mask: bool = False) -> dict[str, Any]:
    if not isinstance(split_context, dict):
        raise ValueError(f"split_context 必须是 dict，收到 {type(split_context).__name__}")
    for key in ("src_rgb", "crop_box"):
        if key not in split_context:
            raise ValueError(f"split_context 缺少必要字段 {key!r}")
    if need_edit_mask and "edit_mask" not in split_context:
        raise ValueError("split_context 缺少必要字段 'edit_mask'")
    return split_context


def _normalize_crop_box(crop_box: Any) -> tuple[int, int, int, int]:
    if not isinstance(crop_box, (tuple, list)) or len(crop_box) != 4:
        raise ValueError(f"crop_box 必须是 4 元组 (x, y, w, h)，收到 {crop_box!r}")
    x, y, w, h = (int(v) for v in crop_box)
    return (x, y, w, h)


class SpriteSplitPrepare:
    """拆图/局部编辑预处理：遮罩填孔 → 外扩裁剪框 → 可选绿幕染色与采样缩放。"""

    CATEGORY = "SpritePipeline/UiSplit"
    FUNCTION = "prepare"
    RETURN_TYPES = ("IMAGE", "SPLIT_CONTEXT", "INT", "INT", "INT", "INT")
    RETURN_NAMES = ("cropped_image", "split_context", "crop_x", "crop_y", "crop_w", "crop_h")

    @classmethod
    def INPUT_TYPES(cls) -> dict[str, Any]:
        return {
            "required": {
                "image": ("IMAGE",),
                "mask": ("MASK",),
                "crop_expand": (
                    "FLOAT",
                    {"default": 1.2, "min": 1.0, "max": 3.0, "step": 0.05},
                ),
                "dye_green": ("BOOLEAN", {"default": False}),
                "mask_fill": ("BOOLEAN", {"default": True}),
                "max_sample_edge": (
                    "INT",
                    {"default": 2048, "min": 768, "max": 4096, "step": 32},
                ),
            }
        }

    def prepare(
        self,
        image: Any,
        mask: Any,
        crop_expand: float = 1.2,
        dye_green: bool = False,
        mask_fill: bool = True,
        max_sample_edge: int = 2048,
    ) -> tuple[Any, dict[str, Any], int, int, int, int]:
        src_rgb_u8, is_torch = _image_to_u8(image, allow_rgba=False)
        mask_f32 = _mask_to_f32(mask)

        height, width = int(src_rgb_u8.shape[0]), int(src_rgb_u8.shape[1])
        if mask_f32.shape != (height, width):
            raise ValueError(
                f"mask 尺寸 {mask_f32.shape[1]}x{mask_f32.shape[0]} 与 image 尺寸 {width}x{height} 不一致"
            )

        bbox, edit_mask_u8 = split_core.edit_mask_of(mask_f32, mask_fill=bool(mask_fill))
        crop_box = _normalize_crop_box(
            split_core.expand_mask(bbox, width, height, ratio=float(crop_expand))
        )
        cropped_rgb_u8 = split_core.prepare_crop(
            src_rgb_u8,
            edit_mask_u8,
            crop_box,
            dye_green=bool(dye_green),
            max_sample_edge=int(max_sample_edge),
        )

        split_context: dict[str, Any] = {
            "src_rgb": src_rgb_u8,
            "edit_mask": edit_mask_u8,
            "crop_box": crop_box,
            "width": width,
            "height": height,
        }
        cx, cy, cw, ch = crop_box
        out_image = _u8_to_image(cropped_rgb_u8, prefer_torch=is_torch)
        return (out_image, split_context, cx, cy, cw, ch)


class SpriteSplitFinishRemove:
    """移除链收尾：生成图缩回裁剪框 → 色彩还原 → 羽化贴回原图并输出裁剪框元数据。"""

    CATEGORY = "SpritePipeline/UiSplit"
    FUNCTION = "finish"
    OUTPUT_NODE = True
    RETURN_TYPES = ("IMAGE", "STRING")
    RETURN_NAMES = ("restored_image", "remove_crop_json")

    @classmethod
    def INPUT_TYPES(cls) -> dict[str, Any]:
        return {
            "required": {
                "generated_image": ("IMAGE",),
                "split_context": ("SPLIT_CONTEXT",),
                "color_restore": (
                    "FLOAT",
                    {"default": 1.0, "min": 0.0, "max": 1.0, "step": 0.05},
                ),
                "expand_pct": (
                    "FLOAT",
                    {"default": 4.0, "min": 0.0, "max": 20.0, "step": 0.5},
                ),
                "feather_pct": (
                    "FLOAT",
                    {"default": 5.0, "min": 0.0, "max": 20.0, "step": 0.5},
                ),
            }
        }

    def finish(
        self,
        generated_image: Any,
        split_context: dict[str, Any],
        color_restore: float = 1.0,
        expand_pct: float = 4.0,
        feather_pct: float = 5.0,
    ) -> dict[str, Any]:
        ctx = _require_split_context(split_context, need_edit_mask=True)
        gen_rgb_u8, is_torch = _image_to_u8(generated_image, allow_rgba=False)
        crop_box = _normalize_crop_box(ctx["crop_box"])

        restored_rgb_u8 = split_core.finish_remove(
            gen_rgb_u8,
            ctx["src_rgb"],
            ctx["edit_mask"],
            crop_box,
            color_restore=float(color_restore),
            expand_pct=float(expand_pct),
            feather_pct=float(feather_pct),
        )

        x, y, w, h = crop_box
        crop_json = json.dumps({"x": x, "y": y, "w": w, "h": h}, ensure_ascii=False)
        out_tensor = _u8_to_image(restored_rgb_u8, prefer_torch=is_torch)
        return {
            "ui": {
                "crop_rect": [x, y, w, h],
                "text": [crop_json],
            },
            "result": (out_tensor, crop_json),
        }


class SpriteSplitFinishCutout:
    """抠图链收尾：校验 RGBA 软透明通道、可选前景色彩匹配并保留完整 4 通道输出。"""

    CATEGORY = "SpritePipeline/UiSplit"
    FUNCTION = "finish"
    OUTPUT_NODE = True
    RETURN_TYPES = ("IMAGE", "STRING")
    RETURN_NAMES = ("cutout_image", "cutout_crop_json")

    @classmethod
    def INPUT_TYPES(cls) -> dict[str, Any]:
        return {
            "required": {
                "generated_image": ("IMAGE",),
                "split_context": ("SPLIT_CONTEXT",),
                "color_restore": (
                    "FLOAT",
                    {"default": 0.0, "min": 0.0, "max": 1.0, "step": 0.05},
                ),
            }
        }

    def finish(
        self,
        generated_image: Any,
        split_context: dict[str, Any],
        color_restore: float = 0.0,
    ) -> dict[str, Any]:
        ctx = _require_split_context(split_context, need_edit_mask=False)
        gen_rgba_u8, is_torch = _image_to_u8(generated_image, allow_rgba=True)
        crop_box = _normalize_crop_box(ctx["crop_box"])

        cutout_rgba_u8 = split_core.finish_cutout(
            gen_rgba_u8,
            ctx["src_rgb"],
            crop_box,
            color_restore=float(color_restore),
        )

        x, y, w, h = crop_box
        crop_json = json.dumps({"x": x, "y": y, "w": w, "h": h}, ensure_ascii=False)
        out_tensor = _u8_to_image(cutout_rgba_u8, prefer_torch=is_torch)
        return {
            "ui": {
                "crop_rect": [x, y, w, h],
                "text": [crop_json],
            },
            "result": (out_tensor, crop_json),
        }


NODE_CLASS_MAPPINGS = {
    "SpriteSplitPrepare": SpriteSplitPrepare,
    "SpriteSplitFinishRemove": SpriteSplitFinishRemove,
    "SpriteSplitFinishCutout": SpriteSplitFinishCutout,
}

NODE_DISPLAY_NAME_MAPPINGS = {
    "SpriteSplitPrepare": "Sprite Split Prepare (裁剪预处理)",
    "SpriteSplitFinishRemove": "Sprite Split Finish Remove (移除贴回)",
    "SpriteSplitFinishCutout": "Sprite Split Finish Cutout (抠图收尾)",
}
