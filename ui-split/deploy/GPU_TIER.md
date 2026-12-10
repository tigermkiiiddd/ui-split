# GPU 层部署：创空间自托管推理（remove_split）

> 定位：拆 UI 的「移除 + 心宝抠图」二合一推理跑在 **ModelScope 创空间 GPU 层**上——
> 访客用网页版时不依赖任何人本地的 ComfyUI / 显卡。**不一定要 ComfyUI，只要能推理就行**：
> GPU 空间跑的是 diffusers 直推服务（`ui-split/gpu-server/`），复现本地 Goohai 工作流的
> 逻辑契约（同一份合同的两个实现；差异清单见下文「近似差异」，别当完全等效宣传）。

## 一、整体结构：两个创空间

```
┌─ 创空间 A（CPU 壳）──────────────┐      ┌─ 创空间 B（GPU）────────────────┐
│ ui-split-server（本仓库现有镜像） │ HTTP │ gpu-server（本文档新加的镜像）    │
│ Dockerfile（已存在）→ 7860       │ ───→ │ Dockerfile.gpu → 7860           │
│ 提供网页 UI / 任务表 / SSE        │      │ Qwen-Image-2.1 + 心宝 LoRA 推理  │
└─────────────────────────────────┘      └─────────────────────────────────┘
        访客浏览器 ⇆ A（自带 ms key 登录）              B 只被 A 调用，不直接对访客
```

- A 空间 = 现状不变（`ui-split/deploy/Dockerfile`，`sdk: docker`，`app_port: 7860`）。
- B 空间 = 新增 GPU 空间，镜像 `ui-split/deploy/Dockerfile.gpu`，**模型不进镜像**：
  容器启动时经 `modelscope download` 拉到数据卷（创空间镜像有磁盘限制，模型 ~15GB 级）。

## 二、B 空间（GPU）创建步骤

1. 新建创空间 → 选 **Docker SDK**、**GPU 规格（A10 24G）**、关联本仓库（或把以下文件**摊平**拷进
   空间仓库根）：`ui-split/gpu-server/**` → 空间根 `gpu-server/`、`ui-split/deploy/Dockerfile.gpu`
   → 空间根 `Dockerfile`、`ui-split/deploy/entrypoint.gpu.sh` → 空间根 `entrypoint.gpu.sh`。
   `Dockerfile.gpu` 的两条 COPY 是相对**空间根**写的（`gpu-server/…`、`entrypoint.gpu.sh`），
   放进 `ui-split/` 子目录会报 `"/gpu-server": not found`。完整组装命令见 `SPACE_PUSH.md` 第二节。
2. 空间 README.md 顶部声明：

   ```yaml
   ---
   sdk: docker
   app_port: 7860
   ---
   ```

3. 空间 Settings 里开**数据卷持久盘**（≥ 25GB：主模型 BF16 ~15GB + LoRA + 依赖余量）。
   没有持久盘则每次重启重下模型（冷启动 +20~40 分钟）。
4. 环境变量（空间 Settings → Secrets/Variables）：

   | 变量 | 必填 | 说明 |
   |---|---|---|
   | `MODEL_ID` | 否 | 默认 `Qwen/Qwen-Image-2.1-Turbo`（ModelScope hub 官方仓；对应 ComfyUI 模板的 turbo int8 UNET）。也支持 fp8 量化变体（如 `unsloth/Qwen-Image-2.1-Turbo-FP8`，省一半显存/磁盘） |
   | `LORA_REPO` | **是** | 自有 LoRA 仓库（如 `tigermkiii/ui-split-lora`），存放 extract v9 对 |
   | `LORA_FILES` | 否 | 抠图 LoRA 文件名表（逗号分隔；默认 `qwen21_extract_v9_s1000.safetensors,qwen21_extract_v9_s1500.safetensors`，两个都下载、按请求 `cutoutLora` 切适配器） |
   | `REMOVE_LORA` / `REDRAW_LORA` | 否 | 移除/重绘链的孤海 LoRA（hub 模式给 LORA_REPO 内文件名；不配 = 基模裸跑，如实降级） |
   | `MANUAL_SIGMAS` | 否 | 采样曲线（默认 ManualSigmas #271 模板 9 段原值） |
   | `HF_ENDPOINT` | 否 | 默认 `https://www.modelscope.cn`，不用改 |
   | `TASK_CAPACITY` | 否 | 内存任务表容量（默认 128） |

5. 验证：空间日志出现 `pipeline ready: {...}`、`GET /health` 返回 `"ready": true`。

## 三、LoRA：自有 v9 对（抠图链）+ 孤海对（移除/重绘链，可选）

**私有仓库（2026-11-28 重建并已验证）**：`tigermkiii/ui-split-lora`——经 CLI
`--visibility private` **显式私有**创建（§23：禁止默认值），匿名探针已验证拉不到（code
10010200001）。含两把自训 v9 LoRA；**GPU 空间拉取需配 `MODELSCOPE_TOKEN`** 环境变量
（owner 在魔搭「访问令牌」页生成后填入空间 env）。

抠图链 LoRA = **自有 extract v9 对**（本地 `models/loras/qwenimage2.1/` 已在训练迭代，
云端从 owner 的 ModelScope repo 拉）：

| 文件 | 角色 |
|---|---|
| `qwen21_extract_v9_s1000.safetensors` | 默认适配器（泛化最稳/保色全场第一），请求不传 `cutoutLora` 即用它 |
| `qwen21_extract_v9_s1500.safetensors` | 可选（`cutoutLora:"s1500"`，实物/真人专项） |

注意：抠图 alpha 是**基模 Qwen-Image-2.1 的 VAE 原生能力**（4 通道解码），v9 LoRA 只是
强化 alpha 质量——不配置 LoRA 服务也能出透明抠图（质量退化、如实降级）。

移除/重绘链的孤海 LoRA（`Qwen2.1_万物移除Remove_GH` / `Qwen2.1 一致性无偏移_GH_V1.0`）
hub 无公开镜像：本地模式从 ComfyUI 目录直读（`REMOVE_LORA`/`REDRAW_LORA`，READ-ONLY——
另有人在做训练替换，新文件落盘后零代码切换）；云端要用需 owner 上传到同一 LORA_REPO。
不配置 = 移除链基模 + 提示词（绿幕染色机制不变），日志如实记降级。

## 四、A 空间（后端）怎么指向 GPU 层

`ui-split/config/providers.json` 已新增 `selfhost` provider（adapter `selfhost_image`，
默认 `baseUrl` = `http://127.0.0.1:7861`）。三种用法：

- **本地调试**：本机起 gpu-server（`GPU_SERVER_FAKE=1 uvicorn app:app --port 7861` 或真 GPU），
  设置页把 selfhost 的 baseUrl 保持默认即可（keyEnvVar 留空 = 不带鉴权头）。
- **指向 GPU 空间**：设置页把 selfhost 的 baseUrl 改成 B 空间的公网 URL
  （形如 `https://<space-id>.ms.show` 或创空间给的稳定域名）。热生效（§12b），不用重启。
- **切角色（把 remove_split 路由到 GPU 层）**：后端契约是**同一任务角色只允许一个模型声明**
  （`ProviderModelResolver.ResolveForTask`：0 个或多于 1 个声明都直接报错）。当前声明者是
  本地 ComfyUI 模型 `qwen-image-2.1-remove-split`。切层 = providers.json 里把 `remove_split`
  从它的 `capabilities.tasks` **挪到** `selfhost-remove-split` 的 `capabilities.tasks`
  （保存即热生效）。**不要两边都写**——那会让所有拆 UI 操作直接报「被多个模型声明」。
  本地还要用 ComfyUI 时再挪回去。

请求鉴权：`keyEnvVar` 配了才带 `X-Api-Key` 头（跨空间公网访问想加一道门时用；
服务端当前不做鉴权校验，公网部署建议在创空间侧配访问令牌或保持空间私有 + 同账号调用）。

## 五、访客点数消耗路径（口径：2026-11-25 平台计划）

- **现在**：访客登录用**自带的 ModelScope key**（providers.json 的 `modelscope` provider 已在）——
  A 空间的 ui-split-server 承载页面与任务编排；remove_split 推理发生在 B 空间，B 不消耗
  访客任何额度（自托管，不按次计费）。
- **将来**：切平台积分网关——访客消费平台点数，平台侧再结算 GPU 时长。
- **成本口径**：B 空间的 A10 时长是**运营成本**（7×24 常驻 vs 按量，看创空间计费档），
  由点数收入覆盖；空闲时段可视运营策略关机/缩容（重启后首请求冷启动）。

## 六、实现对照（GPU 层 diffusers 直推 vs 本地 ComfyUI Goohai 链）

诚实清单（代码里同款注释在 `gpu-server/engine.py` 头部），**不夸口等效**：

1. **抠图 alpha**：基模 Qwen-Image-2.1 的 VAE **原生解码 4 通道 RGBA**（这正是选它做基模的
   原因），服务直接采用模型 soft alpha 输出——模板 #468 存 #464 原始 RGBA 的同口径
   （0.125 阈值链 #466/#467 在模板里无消费者，不实现）。解码路径没给 alpha = 显式报错，
   绝不颜色键控兜底。自有 v9 LoRA（s1000 默认 / s1500 可选）在此基础上**强化** alpha 质量，
   不承担能力本身。
2. **接缝颜色还原**（GH_CropRestore #212 的颜色还原强度=1）未复现；贴回只有 4% 遮罩外扩 +
   5% 羽化。`colorRestore` 参数收下回显、不参与计算。
3. **采样缩放链**（范围钳 [768, 2560] →「将边缩放到 1024」）合成一步；对齐格 16（模板 32）。
   产物贴回原始裁剪框尺寸，输出分辨率不受影响。
4. **LoRA 承载**：抠图链 = 自有 v9 对（s1000 默认 / s1500 可选，请求 `cutoutLora` 选）；
   移除链 = 孤海 万物移除Remove_GH @1.0（env `REMOVE_LORA`，本机 ComfyUI 目录直读；
   不配 = 基模裸跑）；重绘链 = 孤海 一致性无偏移_GH @0.48（env `REDRAW_LORA`，缺省回落
   移除文件）。移除机制 = 绿幕染色 0.4（#204）+ 固定提示词「移除图像中的绿色区域」（#118），
   与模板同口径；遮罩在本模板的接线里不进采样条件（#118/#460 未连 mask 输入——遮罩只用于
   裁剪窗口与贴回）。
5. **步数/sigmas**：ManualSigmas #271 模板 9 段曲线经 env `MANUAL_SIGMAS` 直传 `sigmas=`，
   steps 按模板曲线重采样（与后端 FillSteps 同算法）；Turbo 检查点若锁调度则步数无效（模型卡口径）。

节点级忠实复现对照表随 `nodes/` 工作流交付（mask_io / green_dye / crop_v2 / sigmas /
crop_restore / alpha_out / dual_chain，dual_chain 接注入式采样器，逐步替换近似实现）。

## 七、验证与排错

```bash
# 服务端单测（无 GPU）：25 个契约用例全过
cd ui-split/gpu-server && python -m pytest tests/ -q

# 后端单测（SelfHostProviderTest：提交体/轮询三态/404/鉴权/校验）
dotnet test ui-split/tests/UiSplitServer.Tests.csproj

# 无 GPU 契约联调（FakeRunner）
GPU_SERVER_FAKE=1 uvicorn app:app --port 7861
curl -s localhost:7861/health
```

排错速查：

| 症状 | 看哪 |
|---|---|
| `/health` `ready:false` | 容器日志：模型下载失败/磁盘满/diffusers 版本缺 QwenImage21*（requirements.txt 注释给了主干改装命令） |
| 提交 503 | 管线没装载完或装载失败——别重试提交，先看日志 |
| 轮询 404 | GPU 服务重启丢了内存任务表——后端按失败终态处理，重新提交即可 |
| 抠图无透明（全不透明） | 解码路径没产出 alpha 通道——查 diffusers 版本与 VAE 装载（服务会显式报错，绝不颜色键控兜底） |
| 移除链效果弱 | `REMOVE_LORA` 未配置（基模裸跑降级）——按第三节配上孤海 LoRA |
| 拆 UI 报「被多个模型声明」 | providers.json 里 remove_split 角色声明重复——按第四节把角色挪到一处 |
