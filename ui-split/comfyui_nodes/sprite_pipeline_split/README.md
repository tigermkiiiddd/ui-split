# Sprite Pipeline UI 拆图 ComfyUI 自定义节点

`sprite_pipeline_split` 为 Sprite Pipeline `ui-split` 的本地 ComfyUI 拆图/局部编辑工作流提供预处理与后处理节点，零第三方裁剪黑盒依赖：

- `SpriteSplitPrepare`：遮罩孔洞填充、按外扩倍数计算裁剪框、可选移除链绿幕染色与 32 对齐采样缩放；
- `SpriteSplitFinishRemove`：移除链生成图还原尺寸、Tukey IRLS 色彩匹配与羽化贴回原图，并通过 `ui.crop_rect` 回传裁剪框；
- `SpriteSplitFinishCutout`：抠图链 RGBA 通道校验（缺 Alpha 或全不透明直接报错，不回退颜色键控）与可选前景色彩匹配，完整保留 4 通道输出。

## 1. 安装到本机 ComfyUI

将本目录复制或软链到本机 ComfyUI 的 `custom_nodes/sprite_pipeline_split`：

**Windows（推荐管理员终端软链，或直接复制整个目录）：**

```cmd
mklink /D "D:\ComfyUI\custom_nodes\sprite_pipeline_split" "G:\projects\sprite-pipeline-editor\ui-split\comfyui_nodes\sprite_pipeline_split"
```

**macOS / Linux：**

```bash
ln -s /path/to/sprite-pipeline-editor/ui-split/comfyui_nodes/sprite_pipeline_split /path/to/ComfyUI/custom_nodes/sprite_pipeline_split
```

安装依赖（使用 ComfyUI 对应的 Python 环境，通常已自带 `numpy` 与 `Pillow`）：

```bash
pip install -r requirements.txt
```

完成后重启 ComfyUI，确认日志中已加载 `sprite_pipeline_split`（节点分类：`SpritePipeline/UiSplit`）。

## 2. 所需模型与依赖节点清单

与工作流模板 `ui-split/config/comfyui_workflows/comfyui-qwen21-remove-split.json` 及 `comfyui-qwen21-inpaint.json` 一致：

| 类型 | 文件名 / 节点名 | ComfyUI 放置目录 |
| --- | --- | --- |
| UNet 基模 | `qwen_image_2.1_turbo_int8_convrot.safetensors` | `ComfyUI/models/diffusion_models/` |
| CLIP 文本视觉编码器 | `qwen3vl_8b_int8_convrot.safetensors` | `ComfyUI/models/text_encoders/` |
| VAE | `qwen_image_2.1_vae_bf16.safetensors` | `ComfyUI/models/vae/` |
| 移除链 LoRA | `qwen21_remove_v2_s1500.safetensors` | `ComfyUI/models/loras/qwenimage2.1/` |
| 抠图链 LoRA | `qwen21_extract_v9_s1000.safetensors` | `ComfyUI/models/loras/qwenimage2.1/` |
| 原生编码节点 | `TextEncodeQwenImage21` | ComfyUI 内置（`comfy_extras/nodes_qwen.py`） |

## 3. 在 UI Split 中切换到本地 ComfyUI

编辑 `ui-split/config/providers.json`：

1. 将顶层 `"splitChannel"` 改为 `"local"`；
2. 确认 `"providerId": "comfyui"` 条目的 `"baseUrl"` 指向本机 ComfyUI 地址（默认 `"http://127.0.0.1:8188"`）。

```json
{
  "splitChannel": "local",
  "providers": [
    {
      "providerId": "comfyui",
      "displayName": "本地 ComfyUI",
      "baseUrl": "http://127.0.0.1:8188"
    }
  ]
}
```

保存后配置热生效，无需重启后端即可使用本地 ComfyUI 拆图与局部编辑。

## 4. 离线单元测试

无需安装 ComfyUI 或 PyTorch，在当前目录执行：

```bash
python -m unittest discover -s tests -p "test_*.py" -v
```
