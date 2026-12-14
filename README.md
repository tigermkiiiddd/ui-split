---
sdk: docker
app_port: 7860
license: agpl-3.0
---

<div align="center">

# UI Split

**An AI-Native Game UI Asset Production Workbench: From JSON Layout to 64 Engine-Ready Layers**

[English](README.md) | [简体中文](README.zh-CN.md)

[![License: AGPL-3.0](https://img.shields.io/badge/License-AGPL%203.0-blue.svg)](LICENSE)
[![.NET 8](https://img.shields.io/badge/.NET-8.0-512BD4)](https://dotnet.microsoft.com/)
[![ComfyUI](https://img.shields.io/badge/ComfyUI-Local%20Inference-green)](https://github.com/comfyanonymous/ComfyUI)

</div>

An **AI-Native UI asset production workbench** built for game artists and indie developers. It unifies the game UI pipeline into: **JSON bbox layout → controllable image generation → Agent-driven layer-by-layer decomposition (native 4-channel soft Alpha extraction + seamless background removal) → 768px super-resolution Smart Layers & vector text reconstruction → PSD / asset pack / portable project export**.

Open the app and click **"Load Demo Project"** on the home screen (no login required) to inspect a complete 1920×1080 anime RPG home screen project (64 independent layers, full JSON layout, 59 element bounding boxes, and complete cutout/removal prompts).

---

## Showcase

| 1 Image → 61 Independent Layers | Agent Peeling & Seamless Base Inpaint |
| :---: | :---: |
| ![Exploded 61 Layers](docs/images/01_exploded_layers.jpg) | ![Agent Peeling & Clean Base](docs/images/02_agent_peel_bg.jpg) |

| 768px Super-Res + Editable Vector Text | Engine-Ready Interactive UI |
| :---: | :---: |
| ![HD Smart Layer & Vector Text](docs/images/03_hd_smart_text.jpg) | ![Engine Ready UI](docs/images/04_engine_ready.jpg) |

---

## Core Technical Highlights

### 1. Z-Order "Onion Peeling" + Dual Extract/Remove Chains + Smart Rebuild
Game UIs have heavy overlap (glowing text over buttons, buttons over character art, character art over magic circles and backgrounds). One-shot whole-image segmentation breaks typography, leaves dark fringes, and produces incomplete occlusions. UI Split uses orthogonal dual chains and top-down peeling:
- **Extract Chain (Native 4-Channel Soft Alpha)**: Powered by our custom-trained `Qwen-Image-2.1` extraction LoRA, outputting true RGBA soft transparency directly — preserving outer glow, hair strands, semi-transparent strokes, and glass effects without hard color-keying.
- **Remove Chain (Seamless Base Inpainting)**: Whenever an upper-layer element is adopted, the local removal patch is feathered and pasted back onto the working base (peeling text first to clean button plates, then peeling buttons to clean the background).
- **Smart Rebuild Chain**: Each adoption records before/after base states and affected rectangles. When re-cutting an occluded lower element, the backend automatically computes the removal chain (all higher-Z adopted elements whose bboxes intersect) and rebuilds an unoccluded view without disturbing already-split upper layers.

### 2. 768px Super-Resolution Smart Layers (Logical Size ≠ Pixel Resolution)
Cropping a 100×100 icon from a 1080p canvas produces blurry assets. UI Split automatically upscales masked regions whose long edge is under `768px` (32-aligned) before inference, and stores them as **Smart Layers**:
- Keeps the exact logical position and size on the canvas (e.g., `104×101`);
- Retains crisp `768×736` transparent pixels underneath for high-DPI screens and zooming;
- Standard text (numbers, UIDs, quest labels) is erased from the base and rebuilt as editable vector text layers for easy localization.

### 3. Engineered Agent Skills Instead of Giant Prompts
Reliability across 64 layers comes from encoding senior artist SOPs into structured **Agent Skills** and deterministic backend rules:
- **Layout-Driven + Pixel-Aligned BBoxes**: Generates structured UI from JSON layouts, then enforces pixel-level bbox alignment before cutting.
- **4-Slot Prompt Standard**: Structures cutout and removal prompts into Target / Keep / Exclude / Transparency & Inpaint constraints.
- **Visual Self-Check Loop (Compare)**: Side-by-side inspection of reference crop, checkerboard soft-alpha cutout, post-removal base, and recomposed preview.
- **Full Agent Harness**: On-demand skill activation, dual-track lossless LLM log + append-only marker compaction at 80% context pressure, async `AgentAlarm`, and malformed tool-JSON self-repair.

### 4. Single-Source-of-Truth Architecture & Local-First Persistence
- **Backend (.NET 8 + SkiaSharp + SQLite)**: Layer drafts, undo/redo stacks (CAS concurrency + 3-way merge), split state machine, pixel cropping, and feathered pasting all live in one authoritative backend with SSE event streams.
- **Frontend (React + TypeScript)**: Built-in Photoshop-style layer editor (rulers/guides snapping, layer masks, curves, Smart Layers, vector text, and simultaneous MOSS layout + split-box editing).
- **Local-First & Portable**: Browser IndexedDB incrementally backs up projects (layers, jobs, prompts, chat history) for seamless recovery; one-click export to **PSD / game asset pack / `.uisp.zip`**.

---

## Runtime Modes

- **Offline Local Mode (Primary)**: Connects to local ComfyUI via `config/providers.json` for zero-cost offline inference. ComfyUI **does not need any pre-saved workflows** — all workflow templates live in `config/comfyui_workflows/` and are dispatched directly via `POST /prompt`.
- **Agent Multimodal LLM**: Configure any OpenAI-compatible VLM endpoint (e.g., GLM / Qwen3.5) in `.env` + Settings for layout planning, visual QA, and job orchestration.

---

## Models & Download Links

### 1. Custom UI-Split LoRAs (Required)

Place these in ComfyUI's `models/loras/qwenimage2.1/` directory:

| Purpose | Filename | ModelScope (China) | HuggingFace (Global) | Notes |
| --- | --- | --- | --- | --- |
| **Extract LoRA** | `qwen21_extract_v9_s1000.safetensors` | [tigermkiii/qwen21-extract-v9](https://modelscope.cn/models/tigermkiii/qwen21-extract-v9) | [tigermkiii/qwen21-extract-v9](https://huggingface.co/tigermkiii/qwen21-extract-v9) | Soft-alpha cutout, occlusion completion, and fringe removal |
| **Remove LoRA** | `qwen21_remove_v3_s2000.safetensors` | [tigermkiii/qwen21-remove-v2-s1250](https://modelscope.cn/models/tigermkiii/qwen21-remove-v2-s1250) (`v1.3`) | [tigermkiii/qwen21-remove](https://huggingface.co/tigermkiii/qwen21-remove) | Seamless UI control / text removal & base completion (`v3_s2000`) |

### 2. Upstream Base Models (Local ComfyUI)

| Pipeline | Type | ComfyUI Directory | Filename | ModelScope (China) | HuggingFace (Global) |
| --- | --- | --- | --- | --- | --- |
| **Split / Remove / Inpaint** | UNet | `models/diffusion_models/` | `qwen_image_2.1_turbo_int8_convrot.safetensors` | [Comfy-Org/Qwen-Image-2.1](https://modelscope.cn/models/Comfy-Org/Qwen-Image-2.1) (Official: [Qwen-Image-2.1-Turbo](https://modelscope.cn/models/Qwen/Qwen-Image-2.1-Turbo)) | [Comfy-Org/Qwen-Image-2.1](https://huggingface.co/Comfy-Org/Qwen-Image-2.1) (Official: [Qwen-Image-2.1-Turbo](https://huggingface.co/Qwen/Qwen-Image-2.1-Turbo)) |
| **Split / Remove / Inpaint** | CLIP | `models/text_encoders/` | `qwen3vl_8b_int8_convrot.safetensors` | Same as above (`Comfy-Org/Qwen-Image-2.1`) | Same as above (`Comfy-Org/Qwen-Image-2.1`) |
| **Split / Remove / Inpaint** | VAE | `models/vae/` | `qwen_image_2.1_vae_bf16.safetensors` | Same as above (`Comfy-Org/Qwen-Image-2.1`) | Same as above (`Comfy-Org/Qwen-Image-2.1`) |
| **JSON Layout Generation** | UNet | `models/diffusion_models/` | `moss_image_sft_bf16.safetensors` | [Comfy-Org/MOSS-Image](https://modelscope.cn/models/Comfy-Org/MOSS-Image) (Official: [openmoss/MOSS-Image-SFT](https://modelscope.cn/models/openmoss/MOSS-Image-SFT)) | [Comfy-Org/MOSS-Image](https://huggingface.co/Comfy-Org/MOSS-Image) (Official: [OpenMOSS-Team/MOSS-Image-SFT](https://huggingface.co/OpenMOSS-Team/MOSS-Image-SFT)) |
| **JSON Layout Generation** | CLIP | `models/text_encoders/` | `qwen3.5_9b_int8_convrot.safetensors` | Same as above (`Comfy-Org/MOSS-Image`) | Same as above (`Comfy-Org/MOSS-Image`) |
| **JSON Layout Generation** | VAE | `models/vae/` | `flux2-vae.safetensors` | Same as above (`Comfy-Org/MOSS-Image`) | Same as above (`Comfy-Org/MOSS-Image`) |
| **JSON Layout Gen (Fast Mode)** | LoRA | `models/loras/` | `moss_image_sft_8steps_dmd_lora.safetensors` | Same as above (`Comfy-Org/MOSS-Image`) | Same as above (`Comfy-Org/MOSS-Image`) |

---

## Local Setup (From Scratch)

### Prerequisites
- **.NET 8.0 SDK**
- **Node.js 22 LTS** (22.12.0 or later in the 22.x line) or **Node.js 24 LTS** (with `npm`)
- **Recent ComfyUI** (with built-in `TextEncodeQwenImage21`, `ComfySwitchNode`, `SkipLayerGuidanceDiTSimple`, `EmptyFlux2LatentImage`)

### Steps

1. **Install the Custom ComfyUI Node (Only 1 custom node required)**:
   - Copy or symlink `ui-split/comfyui_nodes/sprite_pipeline_split` into ComfyUI's `custom_nodes/` (requires `numpy` and `Pillow` in ComfyUI's Python environment).
   - Text encoding and generation use ComfyUI's built-in nodes (`TextEncodeQwenImage21`, etc.) — no third-party custom nodes needed.
   - Place all model weights listed above into ComfyUI and restart ComfyUI.

2. **Configure Endpoints & API Keys**:
   - **ComfyUI URL**: `ui-split/config/providers.json` defaults `comfyui.baseUrl` to `http://127.0.0.1:18188`. Update it if your ComfyUI runs on `8188` or another port.
   - **Agent VLM (required for the built-in Agent)**: Copy `ui-split/.env.example` to `ui-split/.env` and fill in your API key, then open **Settings** in the web UI to add an OpenAI-compatible multimodal model (e.g., Qwen3.5 / GLM-4V) and set it as the default text model.

3. **Build & Run**:

```bash
# 1) Build frontend (outputs to ui-split/www)
cd ui-split/web && npm install && npm run build

# 2) Build & start backend (listens on http://127.0.0.1:7860)
cd ../server && dotnet run -c Release -- --port 7860
```

Open `http://127.0.0.1:7860/` in your browser and click **"Load Demo Project"** to explore immediately.

---

## Open Source & Licenses

- **Repository Code**: [AGPL-3.0](LICENSE) (`ui-split/` and `shared/UiSplitPixels/`).
- **Custom UI-Split LoRAs** (`tigermkiii/qwen21-extract-v9`, `tigermkiii/qwen21-remove-v2-s1250`): Hosted on ModelScope (not bundled in this repo) under a **non-commercial custom license** (no commercial use, redistribution, or derivative training), aligned with `Qwen-Image-2.1`.
- **Upstream Base Model Licenses** (referenced by configuration/links only — comply with each upstream license when downloading):
  - **`Qwen/Qwen-Image-2.1-Turbo` (`Comfy-Org/Qwen-Image-2.1`)**: **Qwen Research License Agreement** (**non-commercial research and evaluation only**; commercial use requires separate authorization). Its companion `Qwen3-VL-8B` encoder is **Apache-2.0**.
  - **`OpenMOSS-Team/MOSS-Image-SFT` (`Comfy-Org/MOSS-Image`)**: **Apache-2.0** (commercial use permitted with attribution and license notice); companion `Qwen3.5-9B` and `FLUX.2 VAE` are also **Apache-2.0**.

## Docker Build (Optional)

Docker is **not required** for normal local usage (use the local setup steps above). For containerized deployment, run from the repository root (includes `shared/UiSplitPixels`):

```bash
docker build -f ui-split/deploy/Dockerfile .
```
