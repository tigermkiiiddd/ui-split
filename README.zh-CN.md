---
sdk: docker
app_port: 7860
license: agpl-3.0
---

# UI Split — 从 JSON 精确排版到可进引擎的 64 层游戏 UI 生产线

[English](README.md) | **简体中文**

一个面向游戏美术与独立开发者的 **AI Native UI 资产生产工作台**：将游戏界面的生产链路收敛为 **JSON bbox 精确排版 → 可控出图 → Agent 驱动的分步拆层（原生 4 通道软 Alpha 提取 + 背景无痕移除）→ 768px 超分智能图层与矢量文字重建 → PSD / 素材包 / 工程文件交付**。

打开页面即可在首屏免登录点击 **「加载演示项目」**，直接检视一套完整的 1920×1080 二次元 RPG 主界面工程（64 个独立图层、完整 JSON 版面、59 个拆层元素框与全套抠图/移除提示词）。

---

## 效果展示

| 一张图 → 61 个独立图层 | Agent 分步剥离 + 底图无痕补全 |
| :---: | :---: |
| ![61层爆炸拆解](docs/images/01_exploded_layers.jpg) | ![Agent拆层与底图补全](docs/images/02_agent_peel_bg.jpg) |

| 768px 超分智能图层 + 矢量文字 | 直接进引擎 · 所见即所得 |
| :---: | :---: |
| ![高清超分与矢量字](docs/images/03_hd_smart_text.jpg) | ![直接进引擎](docs/images/04_engine_ready.jpg) |

---

## 核心技术特点

### 1. 按 Z 序「剥洋葱」+ 提取 / 移除双链 + 智能重建
游戏 UI 普遍存在多层叠压（发光字压按钮、按钮压立绘、立绘压法环与背景），一次性整图拆层必然出现字形崩坏、边缘黑边与遮挡残缺。本系统采用正交双链与分层剥离策略：
- **提取链（原生 4 通道软 Alpha）**：基于 `Qwen-Image-2.1` 自训抠图 LoRA，直接输出真实 RGBA 软透明边缘，完整保留发光字外晕、毛发、半透明描边与玻璃材质，不做颜色键控硬切。
- **移除链（底图无痕补全）**：每采用一个上层元素，同步将移除链产出的局部补全结果经羽化遮罩贴回工作底图（先抠文字补按钮底纹，再抠完整按钮补背景云海），确保下层元素暴露完整。
- **移除链智能重建**：每个元素采用时记录前后底图状态与覆盖矩形；重抠被上层压过的底层元素时，自动计算移除链（所有 Z 序更高且 bbox 相交的已采用元素）按序重建无遮挡画面再精抠，不破坏已拆好的上层。

### 2. 768px 超分智能图层（逻辑尺寸与实际像素分离）
常规切图从 1080P 整图裁出 100×100 的小图标必然发糊。本系统在拆层采样阶段对长边不足 `768px` 的遮罩区**自动等比放大至长边 ≥ 768px**（32 对齐）送入模型精抠，落回画布时以 **Smart Layer（智能图层）** 形态保存：
- 画布上保持原始精确坐标与逻辑占位尺寸（如 `104×101`）；
- 底层保留 `768×736` 高清透明像素，适配高分屏或局部放大依然锐利；
- 常规纯文字（数值、UID、任务文案）从底图抹除后直接重建为可编辑矢量文字层，便于本地化与动态换字。

### 3. Agent Skill 工艺工程化，而非堆砌长 Prompt
整套 64 层拆解的稳定性来自把资深美术的拆层 SOP 沉淀为结构化的 **Agent Skill** 与后端确定性规则，而不是让大模型凭通识盲试：
- **版面驱动 + 真实像素量框对齐**：先用 JSON 版面控制整图结构，出图后考虑到扩散模型的几像素偏移，Skill 强制 Agent 先以真实像素对齐 bbox 再开工；
- **四槽位提示词规范**：抠图与移除提示词统一结构化为「目标主体 / 明确保留项 / 明确排除项 / 透明与补全约束」，杜绝误伤邻接元素；
- **视觉自检闭环（Compare）**：支持原图区域 / 棋盘格软 Alpha 抠图 / 移除后底图 / 合成回放多视口核验，发现光晕残留或边缘缺角即调整外扩倍数与提示词重抠，验收通过再落层。
- **完整 Agent Harness**：内置 Skill 目录按需激活、双轨保真日志 + 80% 压力上下文全量压缩（append-only marker 遮蔽，代码原样保留用户原话与已加载 Skill 清单）、异步闹钟唤醒（`AgentAlarm`）以及工具参数坏 JSON 自修复。

### 4. 单一真相架构与本地优先持久化
- **后端（.NET 8 + SkiaSharp + SQLite）**：图层草稿、操作栈（CAS 并发控制 + 三方合并）、拆层状态机、像素裁剪与羽化贴回全收口于单一权威入口，前后端共享统一规则与 SSE 事件流。
- **前端（React + TypeScript）**：内置 PS 风格图层编辑器（标尺与参考线吸附、图层蒙版、曲线、智能图层与矢量文字、MOSS 版面框与拆层框同屏可视化编辑、通用图层加载进度条）。
- **本地优先 + 工程便携**：浏览器 IndexedDB 增量备份用户工程真身（含全部图层像素、拆层作业、提示词与对话记录），容器重启可后台无感恢复；支持一键导出 **PSD / 游戏素材包 / `.uisp.zip` 完整工程文件**。

---

## 运行模式与生态兼容

- **离线本地模式（主力）**：配置 `config/providers.json` 对接本机 ComfyUI 与本地模型权重，全程离线、零接口费运行。ComfyUI **无需预先导入任何 workflow**——工作流模板全在 `config/comfyui_workflows/`，运行时由后端通过 `POST /prompt` 直接下发，ComfyUI 侧只需安装自定义节点 `comfyui_nodes/sprite_pipeline_split/` 并放好下方模型权重。
- **Agent 对话模型**：需在 `.env` 配置任意 OpenAI 兼容多模态大模型接口（如 GLM / Qwen3.5 等），用于版面规划、看图验收与工单调度。

---

## 模型权重与下载地址

### 1. 自训拆层专用 LoRA（必须）

请下载后放到 ComfyUI 的 `models/loras/qwenimage2.1/` 目录：

| 用途 | 文件名 | 魔搭下载地址（国内） | HuggingFace 下载地址（国外） | 说明 |
| --- | --- | --- | --- | --- |
| **抠图 LoRA** | `qwen21_extract_v9_s1000.safetensors` | [tigermkiii/qwen21-extract-v9](https://modelscope.cn/models/tigermkiii/qwen21-extract-v9) | [tigermkiii/qwen21-extract-v9](https://huggingface.co/tigermkiii/qwen21-extract-v9) | 软 Alpha 抠图、大遮挡补全与接触杂物剥离 |
| **移除 LoRA** | `qwen21_remove_v3_s2000.safetensors` | [tigermkiii/qwen21-remove-v2-s1250](https://modelscope.cn/models/tigermkiii/qwen21-remove-v2-s1250)（`v1.3`） | [tigermkiii/qwen21-remove](https://huggingface.co/tigermkiii/qwen21-remove) | UI 控件 / 压框文字无痕抹除与底纹补全（`v3_s2000`） |

### 2. 上游基础模型（ComfyUI 本地推理）

| 链路 | 类型 | ComfyUI 目录 | 文件名 | 国内下载（ModelScope） | 国外下载（HuggingFace） |
| --- | --- | --- | --- | --- | --- |
| **拆层 / 移除 / 局部修补** | UNet | `models/diffusion_models/` | `qwen_image_2.1_turbo_int8_convrot.safetensors` | [Comfy-Org/Qwen-Image-2.1](https://modelscope.cn/models/Comfy-Org/Qwen-Image-2.1)（原版 [Qwen-Image-2.1-Turbo](https://modelscope.cn/models/Qwen/Qwen-Image-2.1-Turbo)） | [Comfy-Org/Qwen-Image-2.1](https://huggingface.co/Comfy-Org/Qwen-Image-2.1)（原版 [Qwen-Image-2.1-Turbo](https://huggingface.co/Qwen/Qwen-Image-2.1-Turbo)） |
| **拆层 / 移除 / 局部修补** | CLIP | `models/text_encoders/` | `qwen3vl_8b_int8_convrot.safetensors` | 同上 `Comfy-Org/Qwen-Image-2.1` | 同上 `Comfy-Org/Qwen-Image-2.1` |
| **拆层 / 移除 / 局部修补** | VAE | `models/vae/` | `qwen_image_2.1_vae_bf16.safetensors` | 同上 `Comfy-Org/Qwen-Image-2.1` | 同上 `Comfy-Org/Qwen-Image-2.1` |
| **JSON 版面生图** | UNet | `models/diffusion_models/` | `moss_image_sft_bf16.safetensors` | [Comfy-Org/MOSS-Image](https://modelscope.cn/models/Comfy-Org/MOSS-Image)（原版 [openmoss/MOSS-Image-SFT](https://modelscope.cn/models/openmoss/MOSS-Image-SFT)） | [Comfy-Org/MOSS-Image](https://huggingface.co/Comfy-Org/MOSS-Image)（原版 [OpenMOSS-Team/MOSS-Image-SFT](https://huggingface.co/OpenMOSS-Team/MOSS-Image-SFT)） |
| **JSON 版面生图** | CLIP | `models/text_encoders/` | `qwen3.5_9b_int8_convrot.safetensors` | 同上 `Comfy-Org/MOSS-Image` | 同上 `Comfy-Org/MOSS-Image` |
| **JSON 版面生图** | VAE | `models/vae/` | `flux2-vae.safetensors` | 同上 `Comfy-Org/MOSS-Image` | 同上 `Comfy-Org/MOSS-Image` |
| **JSON 版面生图（加速档）** | LoRA | `models/loras/` | `moss_image_sft_8steps_dmd_lora.safetensors` | 同上 `Comfy-Org/MOSS-Image` | 同上 `Comfy-Org/MOSS-Image` |

---

## 本地启动（从零安装）

### 前置依赖
- **.NET 8.0 SDK**
- **Node.js 22 LTS**（22.12.0 或更新的 22.x 版本）或 **Node.js 24 LTS**（含 `npm`）
- **较新版 ComfyUI**（需内置 `Qwen-Image-2.1` / `FLUX.2` / `ComfySwitchNode` / `SkipLayerGuidanceDiTSimple` 等节点）

### 安装步骤

1. **安装本仓库 ComfyUI 自定义节点（唯一自定义节点依赖）**：
   - 将 `ui-split/comfyui_nodes/sprite_pipeline_split` 复制或软链接到 ComfyUI 的 `custom_nodes/`（需 ComfyUI Python 环境已装 `numpy`、`Pillow`）。
   - 文本编码与生图全部走 ComfyUI 原生节点（`TextEncodeQwenImage21` 等），无需任何第三方 custom_nodes。
   - 放好上方「模型权重与下载地址」中的全部模型后，重启 ComfyUI。

2. **配置模型与 API Key**：
   - **ComfyUI 地址**：`ui-split/config/providers.json` 中 `comfyui.baseUrl` 默认为 `http://127.0.0.1:18188`，若你的 ComfyUI 监听在 `8188` 请按实际端口修改。
   - **Agent 多模态模型（必须配一个才能用内置 Agent）**：`providers.json` 默认不含文本大模型；复制 `ui-split/.env.example` 为 `ui-split/.env` 填入 API Key 后，启动服务并在网页**「设置」**页添加一个 OpenAI 兼容多模态模型（如 Qwen3.5 / GLM-4V）并设为**默认文本模型**。

3. **构建并启动**：

```bash
# 1) 构建前端（产物输出到 ui-split/www）
cd ui-split/web && npm install && npm run build

# 2) 构建并启动后端（默认监听 http://127.0.0.1:7860）
cd ../server && dotnet run -c Release -- --port 7860
```

启动后浏览器访问 `http://127.0.0.1:7860/`，首屏可点击「加载演示项目」直接体验。

---

## 开源与许可

- **本仓库代码**：[AGPL-3.0](LICENSE)（`ui-split/` 与 `shared/UiSplitPixels/`）。
- **自训拆层 LoRA**（`tigermkiii/qwen21-extract-v9`、`tigermkiii/qwen21-remove-v2-s1250`）：本仓库不含权重文件，托管于魔搭，采用**非商用自定义协议**（禁止商用、再分发与逆向衍生，详见各模型页 `README.md`），与上游 `Qwen-Image-2.1` 协议保持一致。
- **上游基础模型协议**（本仓库仅提供引用配置与下载指引，使用时请遵守各自上游协议）：
  - **`Qwen/Qwen-Image-2.1-Turbo`（`Comfy-Org/Qwen-Image-2.1`）**：**Qwen Research License Agreement**（**仅限非商用研究与评估**，不可直接用于商业用途，商用需另行取得官方授权）；配套 `Qwen3-VL-8B` 文本编码器为 **Apache-2.0**。
  - **`OpenMOSS-Team/MOSS-Image-SFT`（`Comfy-Org/MOSS-Image`）**：**Apache-2.0**（允许商用，需保留原版权声明与 Apache-2.0 协议文本）；配套 `Qwen3.5-9B` 与 `FLUX.2 VAE` 亦为 **Apache-2.0**。

## Docker 构建（可选）

日常本地使用**不需要 Docker**，按上方「本地启动」直接运行即可；如需容器化部署，构建上下文为仓库根目录（包含公共像素库 `shared/UiSplitPixels`）：

```bash
docker build -f ui-split/deploy/Dockerfile .
```
