# -*- coding: utf-8 -*-
"""Sprite Pipeline UI 拆图 ComfyUI 自定义节点与核心算法的离线单元测试。"""

from __future__ import annotations

import json
import sys
import unittest
from pathlib import Path

import numpy as np

# 以包形式导入 sprite_pipeline_split，覆盖与 ComfyUI 一致的相对导入链路。
_PKG_DIR = Path(__file__).resolve().parent.parent
_PARENT_DIR = _PKG_DIR.parent
if str(_PARENT_DIR) not in sys.path:
    sys.path.insert(0, str(_PARENT_DIR))

import sprite_pipeline_split as pkg  # noqa: E402
from sprite_pipeline_split import nodes, split_core  # noqa: E402


def _make_textured_rgb(height: int, width: int) -> np.ndarray:
    """生成带平滑渐变与纹理变化的 RGB uint8 测试图，避免常量图导致校色方差退化。"""
    yy, xx = np.mgrid[0:height, 0:width].astype(np.float32)
    r = 70.0 + 95.0 * (xx / max(1, width - 1)) + 15.0 * np.sin(yy / 7.0)
    g = 65.0 + 90.0 * (yy / max(1, height - 1)) + 15.0 * np.cos(xx / 9.0)
    b = 80.0 + 75.0 * ((xx + yy) / max(1, width + height - 2)) + 12.0 * np.sin((xx - yy) / 11.0)
    return np.stack([r, g, b], axis=-1).clip(0, 255).astype(np.uint8)


def _unwrap_array(result):
    """兼容校色函数返回 ndarray 或 (ndarray, applied) 两种形态。"""
    return result[0] if isinstance(result, tuple) else result


class TestSplitCore(unittest.TestCase):
    """覆盖 split_core 核心纯函数契约。"""

    def test_edit_mask_of_fills_enclosed_hole(self) -> None:
        mask = np.zeros((64, 64), dtype=np.float32)
        mask[16:48, 16:48] = 1.0
        mask[24:40, 24:40] = 0.0  # 被编辑区完全包住的内部孔洞

        bbox_filled, edit_filled = split_core.edit_mask_of(mask, mask_fill=True)
        self.assertEqual(bbox_filled, (16, 16, 32, 32))
        self.assertEqual(edit_filled.dtype, np.uint8)
        self.assertEqual(edit_filled.shape, (64, 64))
        self.assertGreaterEqual(int(edit_filled[32, 32]), 128)  # 内部孔洞已被填满
        self.assertEqual(int(edit_filled[0, 0]), 0)  # 外部保留区保持 0

        bbox_raw, edit_raw = split_core.edit_mask_of(mask, mask_fill=False)
        self.assertEqual(bbox_raw, (16, 16, 32, 32))
        self.assertLess(int(edit_raw[32, 32]), 128)  # 关闭填孔时孔洞保留

    def test_edit_mask_of_rejects_empty_mask(self) -> None:
        empty = np.zeros((32, 32), dtype=np.float32)
        with self.assertRaises(ValueError):
            split_core.edit_mask_of(empty, mask_fill=True)

    def test_expand_mask_formula_and_clamping(self) -> None:
        # e = int(min(123, 124) * (1.2 - 1.0)) = 24
        self.assertEqual(
            split_core.expand_mask((100, 100, 123, 124), 1000, 800, ratio=1.2),
            (76, 76, 171, 172),
        )
        # ratio=1.0 时保持原 bbox
        self.assertEqual(
            split_core.expand_mask((20, 30, 40, 50), 200, 200, ratio=1.0),
            (20, 30, 40, 50),
        )
        # 触碰画布边界时钳制在 [0, width] x [0, height]
        x, y, w, h = split_core.expand_mask((5, 8, 100, 90), 120, 110, ratio=1.5)
        self.assertEqual((x, y, w, h), (0, 0, 120, 110))
        self.assertGreaterEqual(x, 0)
        self.assertGreaterEqual(y, 0)
        self.assertLessEqual(x + w, 120)
        self.assertLessEqual(y + h, 110)

    def test_prepare_crop_clean_and_green_dye(self) -> None:
        src = np.full((800, 800, 3), 100, dtype=np.uint8)
        edit_mask = np.zeros((800, 800), dtype=np.uint8)
        edit_mask[240:560, 240:560] = 255
        crop_box = (0, 0, 800, 800)

        clean = split_core.prepare_crop(
            src, edit_mask, crop_box, dye_green=False, max_sample_edge=2048
        )
        self.assertEqual(clean.dtype, np.uint8)
        self.assertEqual(clean.ndim, 3)
        self.assertEqual(clean.shape[2], 3)
        self.assertEqual(clean.shape[0] % 32, 0)
        self.assertEqual(clean.shape[1] % 32, 0)
        self.assertLessEqual(max(clean.shape[:2]), 2048)
        # 未染色时中心点仍为原灰色 (100, 100, 100)
        cy, cx = clean.shape[0] // 2, clean.shape[1] // 2
        self.assertTrue(np.allclose(clean[cy, cx], [100, 100, 100], atol=2))

        dyed = split_core.prepare_crop(
            src, edit_mask, crop_box, dye_green=True, max_sample_edge=2048
        )
        self.assertEqual(dyed.shape, clean.shape)
        center = dyed[cy, cx].astype(np.int32)
        # 40% 纯绿叠色：R/B 约 60，G 约 162
        self.assertGreater(center[1], center[0] + 60)
        self.assertGreater(center[1], center[2] + 60)
        # 远离编辑区的角落保持原色不被染绿
        self.assertTrue(np.allclose(dyed[8, 8], [100, 100, 100], atol=2))

        # max_sample_edge 封顶生效
        capped = split_core.prepare_crop(
            np.full((1280, 1280, 3), 90, dtype=np.uint8),
            np.zeros((1280, 1280), dtype=np.uint8),
            (0, 0, 1280, 1280),
            dye_green=False,
            max_sample_edge=1024,
        )
        self.assertLessEqual(max(capped.shape[:2]), 1024)
        self.assertEqual(capped.shape[0] % 32, 0)
        self.assertEqual(capped.shape[1] % 32, 0)

    def test_feather_mask_inner_crop_edges_zero_outer_canvas_edges_full(self) -> None:
        img_w, img_h = 200, 200
        edit_mask = np.zeros((img_h, img_w), dtype=np.uint8)
        # 裁剪框贴紧画布左上外边，右下两边落在画布内部；框内整块都是编辑区
        crop_box = (0, 0, 100, 100)
        edit_mask[0:100, 0:100] = 255

        alpha = split_core.feather_mask(
            edit_mask, crop_box, img_w, img_h, expand_pct=4.0, feather_pct=5.0
        )
        self.assertEqual(alpha.shape, (100, 100))
        self.assertGreaterEqual(float(alpha.min()), 0.0)
        self.assertLessEqual(float(alpha.max()), 1.0)

        # 内侧裁图边（右、下）最外圈必须严格归零，防硬切线
        self.assertAlmostEqual(float(alpha[:, -1].max()), 0.0, places=5)
        self.assertAlmostEqual(float(alpha[-1, :].max()), 0.0, places=5)

        # 画布外边（左、上）贴满保持高权重不淡出
        self.assertGreater(float(alpha[0, 0]), 0.95)
        self.assertGreater(float(alpha[0, 40]), 0.95)
        self.assertGreater(float(alpha[40, 0]), 0.95)

        # 全内侧裁剪框：四条边都应归零
        inner_mask = np.zeros((img_h, img_w), dtype=np.uint8)
        inner_box = (50, 50, 100, 100)
        inner_mask[50:150, 50:150] = 255
        inner_alpha = split_core.feather_mask(
            inner_mask, inner_box, img_w, img_h, expand_pct=4.0, feather_pct=5.0
        )
        self.assertAlmostEqual(float(inner_alpha[0, :].max()), 0.0, places=5)
        self.assertAlmostEqual(float(inner_alpha[-1, :].max()), 0.0, places=5)
        self.assertAlmostEqual(float(inner_alpha[:, 0].max()), 0.0, places=5)
        self.assertAlmostEqual(float(inner_alpha[:, -1].max()), 0.0, places=5)

    def test_finish_remove_zero_modification_outside_crop_box(self) -> None:
        src = _make_textured_rgb(200, 200)
        src_snapshot = src.copy()
        edit_mask = np.zeros((200, 200), dtype=np.uint8)
        edit_mask[75:125, 75:125] = 255
        crop_box = (50, 50, 100, 100)

        # 刻意给不同于裁剪框尺寸的生成图，验证会自动缩放回裁剪框尺寸
        gen = np.full((128, 128, 3), (20, 210, 45), dtype=np.uint8)
        restored = split_core.finish_remove(
            gen,
            src,
            edit_mask,
            crop_box,
            color_restore=0.0,
            expand_pct=4.0,
            feather_pct=5.0,
        )

        self.assertEqual(restored.shape, src.shape)
        self.assertEqual(restored.dtype, np.uint8)
        # 输入原图不可被原地篡改
        self.assertTrue(np.array_equal(src, src_snapshot))

        # 裁剪框外逐像素零改动
        x, y, w, h = crop_box
        outside = np.ones((200, 200), dtype=bool)
        outside[y : y + h, x : x + w] = False
        self.assertTrue(np.array_equal(restored[outside], src[outside]))

        # 编辑区中心已贴回生成色
        self.assertTrue(np.allclose(restored[100, 100], [20, 210, 45], atol=2))

    def test_color_match_crop_reduces_channel_shift(self) -> None:
        ref = _make_textured_rgb(128, 128)
        shift = np.array([-12, 10, -8], dtype=np.int16)
        shifted = np.clip(ref.astype(np.int16) + shift, 0, 255).astype(np.uint8)

        mae_before = float(np.abs(shifted.astype(np.float32) - ref.astype(np.float32)).mean())
        self.assertGreater(mae_before, 8.0)

        matched = _unwrap_array(split_core.color_match_crop(shifted.copy(), ref, 1.0))
        self.assertEqual(matched.shape, ref.shape)
        self.assertEqual(matched.dtype, np.uint8)
        mae_after = float(np.abs(matched.astype(np.float32) - ref.astype(np.float32)).mean())
        self.assertLess(mae_after, 2.5)

        unchanged = _unwrap_array(split_core.color_match_crop(shifted.copy(), ref, 0.0))
        self.assertTrue(np.array_equal(unchanged, shifted))

    def test_color_match_cutout_matches_foreground_and_preserves_alpha(self) -> None:
        ref = _make_textured_rgb(128, 128)
        shift = np.array([-12, 10, -8], dtype=np.int16)
        fg_shifted = np.clip(ref.astype(np.int16) + shift, 0, 255).astype(np.uint8)

        cutout = np.zeros((128, 128, 4), dtype=np.uint8)
        cutout[:, :, :3] = 5  # 透明背景保留特定 RGB，验证校色不动透明区
        cutout[20:108, 20:108, :3] = fg_shifted[20:108, 20:108]
        cutout[20:108, 20:108, 3] = 255
        alpha_before = cutout[:, :, 3].copy()

        mae_before = float(
            np.abs(
                cutout[20:108, 20:108, :3].astype(np.float32)
                - ref[20:108, 20:108].astype(np.float32)
            ).mean()
        )
        self.assertGreater(mae_before, 8.0)

        matched = _unwrap_array(split_core.color_match_cutout(cutout.copy(), ref, 1.0))
        self.assertEqual(matched.shape, cutout.shape)
        self.assertEqual(matched.dtype, np.uint8)
        # Alpha 通道逐比特不变
        self.assertTrue(np.array_equal(matched[:, :, 3], alpha_before))
        # 透明区 RGB 不动
        transparent = alpha_before == 0
        self.assertTrue(np.array_equal(matched[transparent, :3], cutout[transparent, :3]))
        # 前景不透明区偏色显著收敛
        mae_after = float(
            np.abs(
                matched[20:108, 20:108, :3].astype(np.float32)
                - ref[20:108, 20:108].astype(np.float32)
            ).mean()
        )
        self.assertLess(mae_after, 2.5)

    def test_finish_cutout_validates_alpha_and_preserves_rgba(self) -> None:
        src = _make_textured_rgb(128, 128)
        crop_box = (16, 16, 96, 96)

        # 3 通道 RGB 必须显式报错，绝不颜色键控兜底
        rgb_only = np.full((96, 96, 3), 120, dtype=np.uint8)
        with self.assertRaises(ValueError):
            split_core.finish_cutout(rgb_only, src, crop_box, color_restore=0.0)

        # 4 通道但全不透明必须报错
        opaque_rgba = np.full((96, 96, 4), 255, dtype=np.uint8)
        with self.assertRaises(ValueError):
            split_core.finish_cutout(opaque_rgba, src, crop_box, color_restore=0.0)

        # 合法 4 通道 RGBA 完整保留 4 通道
        valid_rgba = np.zeros((96, 96, 4), dtype=np.uint8)
        valid_rgba[20:76, 20:76, :3] = src[36:92, 36:92]
        valid_rgba[20:76, 20:76, 3] = 255
        out = split_core.finish_cutout(valid_rgba, src, crop_box, color_restore=0.0)
        self.assertEqual(out.shape, (96, 96, 4))
        self.assertEqual(out.dtype, np.uint8)
        self.assertTrue(np.array_equal(out[:, :, 3], valid_rgba[:, :, 3]))


class TestComfyNodesContract(unittest.TestCase):
    """覆盖 3 个 ComfyUI 节点的注册映射、端口签名与 ui.crop_rect 输出契约。"""

    def test_package_mappings(self) -> None:
        expected = {
            "SpriteSplitPrepare": nodes.SpriteSplitPrepare,
            "SpriteSplitFinishRemove": nodes.SpriteSplitFinishRemove,
            "SpriteSplitFinishCutout": nodes.SpriteSplitFinishCutout,
        }
        self.assertEqual(pkg.NODE_CLASS_MAPPINGS, expected)
        self.assertEqual(set(pkg.NODE_DISPLAY_NAME_MAPPINGS.keys()), set(expected.keys()))

    def test_node_schemas(self) -> None:
        prep = nodes.SpriteSplitPrepare
        prep_req = prep.INPUT_TYPES()["required"]
        self.assertEqual(prep_req["image"], ("IMAGE",))
        self.assertEqual(prep_req["mask"], ("MASK",))
        self.assertEqual(prep_req["crop_expand"][0], "FLOAT")
        self.assertEqual(prep_req["crop_expand"][1]["default"], 1.2)
        self.assertEqual(prep_req["dye_green"], ("BOOLEAN", {"default": False}))
        self.assertEqual(prep_req["mask_fill"], ("BOOLEAN", {"default": True}))
        self.assertEqual(prep_req["max_sample_edge"][0], "INT")
        self.assertEqual(prep_req["max_sample_edge"][1]["default"], 2048)
        self.assertEqual(
            prep.RETURN_TYPES,
            ("IMAGE", "SPLIT_CONTEXT", "INT", "INT", "INT", "INT"),
        )
        self.assertEqual(
            prep.RETURN_NAMES,
            ("cropped_image", "split_context", "crop_x", "crop_y", "crop_w", "crop_h"),
        )
        self.assertEqual(prep.CATEGORY, "SpritePipeline/UiSplit")

        rem = nodes.SpriteSplitFinishRemove
        self.assertTrue(rem.OUTPUT_NODE)
        rem_req = rem.INPUT_TYPES()["required"]
        self.assertEqual(rem_req["generated_image"], ("IMAGE",))
        self.assertEqual(rem_req["split_context"], ("SPLIT_CONTEXT",))
        self.assertEqual(rem_req["color_restore"][1]["default"], 1.0)
        self.assertEqual(rem_req["expand_pct"][1]["default"], 4.0)
        self.assertEqual(rem_req["feather_pct"][1]["default"], 5.0)
        self.assertEqual(rem.RETURN_TYPES, ("IMAGE", "STRING"))
        self.assertEqual(rem.RETURN_NAMES, ("restored_image", "remove_crop_json"))

        cut = nodes.SpriteSplitFinishCutout
        self.assertTrue(cut.OUTPUT_NODE)
        cut_req = cut.INPUT_TYPES()["required"]
        self.assertEqual(cut_req["generated_image"], ("IMAGE",))
        self.assertEqual(cut_req["split_context"], ("SPLIT_CONTEXT",))
        self.assertEqual(cut_req["color_restore"][1]["default"], 0.0)
        self.assertEqual(cut.RETURN_TYPES, ("IMAGE", "STRING"))
        self.assertEqual(cut.RETURN_NAMES, ("cutout_image", "cutout_crop_json"))

    def test_end_to_end_numpy_pipeline_and_ui_crop_rect(self) -> None:
        src_u8 = _make_textured_rgb(200, 200)
        src_batch = (src_u8.astype(np.float32) / 255.0)[None, ...]  # [1, H, W, 3]
        mask_batch = np.zeros((1, 200, 200), dtype=np.float32)
        mask_batch[0, 60:140, 60:140] = 1.0

        prep_node = nodes.SpriteSplitPrepare()
        cropped_img, split_ctx, cx, cy, cw, ch = prep_node.prepare(
            image=src_batch,
            mask=mask_batch,
            crop_expand=1.2,
            dye_green=True,
            mask_fill=True,
            max_sample_edge=1024,
        )

        self.assertIsInstance(cropped_img, np.ndarray)
        self.assertEqual(cropped_img.ndim, 4)
        self.assertEqual(cropped_img.shape[0], 1)
        self.assertEqual(cropped_img.shape[3], 3)
        self.assertEqual(cropped_img.dtype, np.float32)
        self.assertEqual(
            set(split_ctx.keys()),
            {"src_rgb", "edit_mask", "crop_box", "width", "height"},
        )
        self.assertEqual(split_ctx["crop_box"], (cx, cy, cw, ch))
        self.assertEqual((split_ctx["width"], split_ctx["height"]), (200, 200))

        # 移除链节点：验证 ui.crop_rect / ui.text / result 契约与框外零改动
        gen_remove = np.full(cropped_img.shape, 0.25, dtype=np.float32)
        rem_node = nodes.SpriteSplitFinishRemove()
        rem_out = rem_node.finish(
            generated_image=gen_remove,
            split_context=split_ctx,
            color_restore=0.0,
            expand_pct=4.0,
            feather_pct=5.0,
        )
        self.assertEqual(rem_out["ui"]["crop_rect"], [cx, cy, cw, ch])
        restored_img, rem_json = rem_out["result"]
        self.assertEqual(rem_out["ui"]["text"], [rem_json])
        self.assertEqual(json.loads(rem_json), {"x": cx, "y": cy, "w": cw, "h": ch})
        self.assertEqual(restored_img.shape, (1, 200, 200, 3))
        self.assertEqual(restored_img.dtype, np.float32)

        # 抠图链节点：验证 RGBA 4 通道完整保留与 ui.crop_rect
        gen_cutout = np.zeros((1, ch, cw, 4), dtype=np.float32)
        gen_cutout[0, 10 : ch - 10, 10 : cw - 10, :3] = 0.7
        gen_cutout[0, 10 : ch - 10, 10 : cw - 10, 3] = 1.0
        cut_node = nodes.SpriteSplitFinishCutout()
        cut_out = cut_node.finish(
            generated_image=gen_cutout,
            split_context=split_ctx,
            color_restore=0.0,
        )
        self.assertEqual(cut_out["ui"]["crop_rect"], [cx, cy, cw, ch])
        cutout_img, cut_json = cut_out["result"]
        self.assertEqual(cut_out["ui"]["text"], [cut_json])
        self.assertEqual(json.loads(cut_json), {"x": cx, "y": cy, "w": cw, "h": ch})
        self.assertEqual(cutout_img.shape, (1, ch, cw, 4))
        self.assertEqual(cutout_img.dtype, np.float32)
        self.assertAlmostEqual(float(cutout_img[0, 0, 0, 3]), 0.0, places=5)
        self.assertAlmostEqual(float(cutout_img[0, ch // 2, cw // 2, 3]), 1.0, places=5)

        # 抠图链节点收到 3 通道 RGB 或全不透明 RGBA 时按 finish_cutout 报错
        with self.assertRaises(ValueError):
            cut_node.finish(
                generated_image=np.full((1, ch, cw, 3), 0.5, dtype=np.float32),
                split_context=split_ctx,
                color_restore=0.0,
            )
        with self.assertRaises(ValueError):
            cut_node.finish(
                generated_image=np.ones((1, ch, cw, 4), dtype=np.float32),
                split_context=split_ctx,
                color_restore=0.0,
            )

    def test_torch_tensor_roundtrip_if_available(self) -> None:
        if nodes.torch is None:
            self.skipTest("当前离线环境未安装 torch")
        torch = nodes.torch
        src_u8 = _make_textured_rgb(160, 160)
        img_t = torch.from_numpy((src_u8.astype(np.float32) / 255.0)[None, ...])
        mask_np = np.zeros((1, 160, 160), dtype=np.float32)
        mask_np[0, 40:120, 40:120] = 1.0
        mask_t = torch.from_numpy(mask_np)

        prep_out, split_ctx, cx, cy, cw, ch = nodes.SpriteSplitPrepare().prepare(
            image=img_t, mask=mask_t, crop_expand=1.2, dye_green=False, mask_fill=True
        )
        self.assertIsInstance(prep_out, torch.Tensor)
        self.assertEqual(tuple(prep_out.shape[:1]), (1,))
        self.assertEqual(tuple(prep_out.shape[3:]), (3,))

        rem_out = nodes.SpriteSplitFinishRemove().finish(
            generated_image=torch.full_like(prep_out, 0.4),
            split_context=split_ctx,
            color_restore=0.0,
        )
        self.assertIsInstance(rem_out["result"][0], torch.Tensor)
        self.assertEqual(rem_out["ui"]["crop_rect"], [cx, cy, cw, ch])


if __name__ == "__main__":
    unittest.main()
