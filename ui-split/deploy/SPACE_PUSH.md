# 创空间推送 — 组装、验证、推送命令（现行口径 2026-11-29）

两个空间，各推一个**独立 git 仓库**：

| 空间 | 平台仓库 | 镜像来源 | 档位 |
|---|---|---|---|
| A · 产品本体 | `tigermkiii/ui-split-app` | `ui-split/deploy/Dockerfile` | CPU |
| B · 拆图推理 | `tigermkiii/ui-split-gpu` | `ui-split/deploy/Dockerfile.gpu` | GPU（A10 24G） |

**A 空间组装/推送一律跑 `ui-split/deploy/push-space.sh`，禁止再手工 `cp -r`**（今天手工漏拷 `shared/`
导致空间构建报 `"/shared": not found`）。B 空间布局不同（`gpu-server/` 摊在根上），仍按第二节手工组装。

**关键区别（两空间的构建上下文不一样，别搞混）**：

- **A 空间**：构建上下文 = **空间仓库根**，空间仓库里必须有 `Dockerfile` + `ui-split/` + `shared/`
  （`shared/UiSplitPixels` 是 `ui-split/server` 的 ProjectReference，少了它 dotnet publish 必炸）。
- **B 空间**：构建上下文 = **空间仓库根**，但 `Dockerfile.gpu` 的 COPY 路径是 `gpu-server/…` 与
  `entrypoint.gpu.sh`（**相对空间根，不带 `ui-split/` 前缀**）——所以 B 空间仓库里 `gpu-server/` 与
  `entrypoint.gpu.sh` 必须摊在根上。`ui-split/deploy/Dockerfile.gpu` 的注释写「上下文 = 仓库根」
  是错的，实际的 COPY 只能吃空间根布局；组装时把 `Dockerfile.gpu` 改名成根 `Dockerfile` 即可。

---

## 零、先在本机验证（推荐每次推之前跑一遍）

A 空间（在**主仓库根**执行；构建上下文必须是仓库根，否则 `shared/` 拷不到）：

```bash
cd /g/projects/sprite-pipeline-editor

# 1) 构建（约 2–3 分钟；首次数 npm install + nuget 还原更久）
docker build -f ui-split/deploy/Dockerfile -t ui-split:space-cpu .

# 2) 起容器（宿主端口随意，容器内固定 7860）
docker run -d --name uisplit-verify -p 17860:7860 ui-split:space-cpu
sleep 8

# 3) 三项验收（应依次是：200 / 200 + UI Split 标题 / 200）
curl -s -o /dev/null -w 'health %{http_code}\n' http://127.0.0.1:17860/api/health
curl -s http://127.0.0.1:17860/ | head -c 200; echo
curl -s -o /dev/null -w 'providers %{http_code}\n' http://127.0.0.1:17860/api/providers

# 4) 装配日志（首行应见 providers=<配置里的 provider 数> withKey=0 adapters=6）
docker logs uisplit-verify

# 5) 收工
docker rm -f uisplit-verify
```

**容器内配置必须是 cloud 通道**（构建阶段已自动施加，无需手动改）：

```bash
docker run --rm --entrypoint sh ui-split:space-cpu -c \
  'head -2 /app/config/providers.json; ls /app/config/'
# 期望：{ "splitChannel": "cloud", ...  且列出的文件里【没有】providers.local.json
```

原理：`ui-split/deploy/providers.deploy.json`（部署档案）+ `apply-deploy-profile.mjs`（施加器）在
Dockerfile 的 `deployconfig` 阶段把「部署与本地不同的那几处」**增量**叠加到仓库那份
`ui-split/config/providers.json` 之上，产出镜像内 `/app/config/providers.json`。仓库那份不被改写。

- 部署档案只写结构性差异（`splitChannel` + 两个拆图链角色的魔搭声明者），**不复制模型清单**——
  模型清单永远单源（仓库那份）；复制品会静默过期。
- 施加是**增量**的：只补声明，不摘除本地族的同名声明。后端通道闸
  （`ProviderModelResolver.ResolveForTask`）先按 adapter 过滤再查唯一，所以「本地族与魔搭族各声明
  一份、通道选一族」是**设计形态**：`local` 通道解析到 ComfyUI 族、`cloud` 通道解析到魔搭族。
- 施加器按后端同一判据校验（引用的模型必须存在；部署通道下每个受闸角色必须恰好解析出一个），
  任何一条不成立 → **构建失败**。改差异 = 编辑 `ui-split/deploy/providers.deploy.json`。

> **私有配置陷阱（已封死，别拆掉）**：服务端 `ProviderConfigLoader.LoadDoc` 会优先读同目录的
> `providers.local.json`（整份替换 `providers.json`，开发者私人配置，被 `.gitignore` 挡住）。
> 它一旦进镜像，上面施加的部署配置会被**整份顶掉**且不报错。三道拦截：
> `Dockerfile.dockerignore` 排除它 + `deployconfig` 阶段发现它就构建失败 +
> `push-space.sh` 自检见它（或任何 `bin/obj/node_modules/.gen/www/.env`）即拒绝推送。

---

## 一、A 空间 · 产品本体（CPU）

### 1.1 组装 + 推送 = 一条命令

```bash
cd /g/projects/sprite-pipeline-editor

# 只组装 + 自检 + 打印树，不联网不推送（每次推之前先跑这个）
bash ui-split/deploy/push-space.sh --dry-run

# 组装 + 自检 + 在空间 master 上接新提交并推送（凭证自动读 ~/.modelscope/credentials/git_token）
bash ui-split/deploy/push-space.sh
```

脚本做的事（细节都在脚本头部注释里）：

1. `git archive HEAD ui-split shared/UiSplitPixels LICENSE | tar -x` 从**提交**导出，不碰工作区——
   `bin/ obj/ node_modules/ www/ .gen/ providers.local.json .env` 天然进不来，未提交的改动也不会混进去
   （脚本开头会列出「这些未提交改动不会进空间树」，看见就别推）。
2. 删掉 A 空间用不到的 `ui-split/tests/`、`ui-split/gpu-server/`（后者属 B 空间）。
3. 补空间根三件：`Dockerfile` ← `deploy/Dockerfile`、`.dockerignore` ← `deploy/Dockerfile.dockerignore`、
   `README.md` ← `ui-split/README.md`（自带 `sdk: docker` + `app_port: 7860` 头）；仓库根的 `LICENSE`
   一并带过去（AGPL 分发随附许可全文）。
4. 自检 14 项，**缺一即非零退出**，失败项逐条打 `[FAIL]` 并说明缺什么：
   两棵树的 csproj/package.json/package-lock、`settings.json`、Dockerfile 真正 COPY 的落点
   （`config/providers.json`、施加器、部署档案）、`Dockerfile` 含 `COPY shared/`、README 两个 yaml 头、
   以及全树没有 `bin/ obj/ node_modules/ .gen/ www/ providers.local.json .env`。
5. 拉空间 `master`，树完全一样就不推（不触发重新构建）；不一样就以远端最新提交为父、本次组装的树为内容
   造一个新提交，**普通快进推送**。空间 `master` 是保护分支，禁 force push（实测被拒）；也不做 merge——
   merge 会把只在远端的文件一直留着（曾留下手工拷进去的 `config/user_prefs.json`），源仓库删了的东西删不掉。

常用参数：`--stage-dir DIR`（默认 mktemp 临时目录；留 staging 复查用）、`--ref REF`（默认 HEAD）、
`--repo-url URL`、`--branch NAME`、`-m MSG`。凭证文件路径可用 `SPACE_TOKEN_FILE` 覆盖。

> **token 怎么用**：脚本读 `~/.modelscope/credentials/git_token`，只在本进程内拼成
> `https://oauth2:<token>@host/...` 交给 git（魔搭只认这种形式；`credential.helper` 注入会被当匿名身份拒绝）。
> **不写进 remote 配置、不进仓库文件**；git 报错输出会自动去掉 URL 里的凭据（git 2.55 实测）。

组装出来的树（空间根，构建上下文 = 空间根）：

```
Dockerfile      .dockerignore     README.md     LICENSE
ui-split/       ← web server config deploy settings.json（tests/、gpu-server/ 已剔除）
shared/UiSplitPixels/
```

### 1.2 自检 staging 是否可构建（可选但强烈建议）

```bash
cd /d/space-cpu-stage        # 换成你 --stage-dir 给的目录
docker build -t ui-split:stage-check .
docker run -d --name stage-check -p 17861:7860 ui-split:stage-check && sleep 8
curl -s -o /dev/null -w 'stage health %{http_code}\n' http://127.0.0.1:17861/api/health
docker rm -f stage-check
```

### 1.3 推送

就是 1.1 里不带 `--dry-run` 的那条命令。失败时 staging 会保留并打印路径，可进去手工排查。

### 1.4 空间侧设置（必须在网页 UI 里做）

1. 打开 https://www.modelscope.cn/studios/tigermkiii/ui-split-app
2. **可见性 = 私有**（`§23`：对外创建禁止依赖平台默认值；自训 LoRA 已在私有仓，产品空间同样先私有）。
3. **SDK = Docker**、**端口 = 7860**（README 头已声明，但平台首次创建时以 UI 选择为准）。
4. 数据卷（可选但建议）：挂一个持久盘到 `/app/.gen`，否则每次重建丢 SQLite 与素材。
5. **首次部署要点一次「部署」引导**——平台对从未部署过的空间有 first-deploy 锁，`git push`
   成功也不会自动起构建。这一步只能用户在网页点，CLI 无法代劳。
6. 环境变量：A 空间**不需要**任何密钥（访客自带魔搭 token，走会话内存）。**绝不要**把
   运营者 token 配进 A 空间——cloud 通道的提交侧已强制访客身份、`.env` 不回落。

---

## 二、B 空间 · 拆图推理（GPU）

### 2.1 组装 staging（上下文 = 空间根，`gpu-server/` 摊在根上）

```bash
cd /g/projects/sprite-pipeline-editor
GSTAGE=/d/space-gpu-stage

rm -rf "$GSTAGE" && mkdir -p "$GSTAGE"

cp ui-split/deploy/Dockerfile.gpu        "$GSTAGE/Dockerfile"   # 改名：空间根就叫 Dockerfile
cp ui-split/deploy/entrypoint.gpu.sh     "$GSTAGE/entrypoint.gpu.sh"
cp -r ui-split/gpu-server                "$GSTAGE/gpu-server"

rm -rf "$GSTAGE/gpu-server/__pycache__" "$GSTAGE/gpu-server/.pytest_cache"
```

`README.md`（空间根，必须带 yaml 头）：从 `ui-split/gpu-server/README.md` 拷，确认开头是

```yaml
---
sdk: docker
app_port: 7860
---
```

### 2.2 自检（可选）

```bash
cd "$GSTAGE"
docker build -t ui-split-gpu:stage-check .     # 只验 COPY/装依赖；不含模型，镜像 ~8GB，耗时长
```

无 GPU 的可跳过本步，靠空间侧构建日志判断（首次 ~20–40 分钟，pip 装 torch/diffusers 占大头）。

### 2.3 推送

```bash
cd "$GSTAGE"
git init
git add -A
git commit -m "ui-split GPU 推理层（A10）：Qwen-Image-2.1-Turbo + v9 LoRA"
git branch -M master
git remote add origin https://www.modelscope.cn/studios/tigermkiii/ui-split-gpu.git
git push --force origin master
```

（远端 `master` 当前就在 `8628c1b`，与本地 staging 一致；有改动时按上面覆盖推。）

### 2.4 空间侧设置

1. 可见性 = **私有**。
2. **档位 = GPU（A10 24G）**，SDK = Docker，端口 = 7860。
3. 数据卷 ≥ 25GB 挂到 `/data`（模型 BF16 ~15GB + LoRA + 余量）；不挂 = 每次重启重下模型（冷启动 +20~40 分钟）。
4. 环境变量：

   | 变量 | 必填 | 值 / 说明 |
   |---|---|---|
   | `LORA_REPO` | 是 | `tigermkiii/ui-split-lora`（私有） |
   | `LORA_FILES` | 否 | `qwen21_extract_v9_s1000.safetensors,qwen21_extract_v9_s1500.safetensors`（缺省即此值） |
   | `MODELSCOPE_TOKEN` | 是 | owner 访问令牌（拉私有 LoRA 仓；未配 = 不挂 LoRA、降级启动） |
   | `REMOVE_LORA` / `REDRAW_LORA` | 否 | 移除/重绘链 LoRA（未上传到 hub = 基模裸跑，日志记降级） |
   | `MODEL_ID` | 否 | 默认 `Qwen/Qwen-Image-2.1-Turbo` |
   | `TASK_CAPACITY` | 否 | 默认 128 |
5. 首次部署同样要点网页的「部署」引导。

> 注意：`entrypoint.gpu.sh` 拉 LoRA 的文件名表读 `LORA_FILES`（逗号分隔，与 `qwen_runner.py` 同一个
> 变量）；缺省 = 两个 v9 档。改名/换仓库时两处不用再分头改。

### 2.5 两个空间怎么连起来

A 空间的 `selfhost` provider 默认 `baseUrl` 是 `http://127.0.0.1:7861`。部署后到 A 空间的设置页，
把 `selfhost` 的 baseUrl 改成 B 空间的公网地址（形式如 `https://<space-id>.ms.show`）。热生效，不用重启。

**当前 A 空间的部署档案把部署通道定成 `cloud`**（`splitChannel`），拆图链角色在 cloud 通道下解析到
魔搭 API 条目，所以默认不走 B 空间。要用 B 空间推理：把 `providers.deploy.json` 的 `splitChannel`
改成 `local`，并给 `selfhost/selfhost-remove-split` 补 `remove_split` 声明（写进 `ensureTaskRoles`），
然后重新构建推送 A 空间——`local` 通道只解析非魔搭条目，这样才轮到自托管那条。

> cloud 闸只认 `adapter=modelscope_image_task`；自托管条目 adapter 是 `selfhost_image`，
> 挂在 cloud 通道下会被直接滤掉。改完务必让施加器跑过（它会在通道下校验可解析性）。

---

## 三、自动镜像：本机 pre-push 钩子（不用 CI，不配任何额外东西）

**空间仓库 = 本仓库的只读镜像，禁止手工 cp。** 推送的唯一实现是 `push-space.sh`（1.1）；
自动化只靠本机 git 钩子 `.git/hooks/pre-push` 调它，凭证直接用本机的 `~/.modelscope/credentials/git_token`。
（CI 版本已删：用户定，不在 GitHub 配 secret。）

### 3.1 什么时候触发

`git push` 到 GitHub 的 `feat/*` 或 `master` 分支时，在推 GitHub **之前**执行：

- 镜像的是**这次被推的那个提交**（钩子把它作为 `--ref` 传给脚本），不是当前检出的 HEAD；
- 空间里已经是这棵树就不推；
- 推上去后魔搭会**自动开始发布**（约 10 分钟）；刚推完的短时间里空间文件页会提示「文件有更新，与已部署内容不一致」，那是发布还没起来的过渡态，不用手点（2026-11-29 实测）；
- 镜像失败只打印原因，**不阻断** GitHub 推送；修好后手动 `bash ui-split/deploy/push-space.sh` 补推；
- 推魔搭空间仓库本身时不触发（防递归）；`git push --no-verify` 可以跳过。

注意：`.git/hooks/` 不进版本库，换一台机器 / 重新 clone 要重新放这个钩子。

### 3.2 空间仓库名（已核实）

A 空间实际仓库是 **`tigermkiii/ui-split-app`**（`push-space.sh` 的 `REPO_URL_DEFAULT`；换空间只改这一处或传 `--repo-url`）。
`tigermkiii/ui-split` 只有平台初始化提交，是空壳。

### 3.3 只覆盖 A 空间

B 空间（GPU 拆图推理）布局不同（`gpu-server/` 摊在根上 + `entrypoint.gpu.sh`），不在脚本与钩子范围内，照 2.1 手工组装。

---

## 四、排错

| 现象 | 原因 / 处理 |
|---|---|
| 空间构建日志报 `"/gpu-server": not found` | B 空间把 `gpu-server/` 放进了 `ui-split/` 子目录。`Dockerfile.gpu` 的 COPY 路径相对空间根，必须摊平。 |
| 空间构建报 `"/ui-split": not found` | A 空间漏拷 `ui-split/` 或 `shared/`，或构建上下文没设成空间根。 |
| 构建过了但访问 404 / 空页 | README.md 少了 `sdk: docker` + `app_port: 7860` 的 yaml 头，或端口填的不是 7860。 |
| 镜像里 `splitChannel` 是 `local` | 没走 `ui-split/deploy/Dockerfile`（用的是别处的简化版），或 `deployconfig` 阶段没跑起来。 |
| 镜像里出现了 `providers.local.json` | 开发机私有配置漏进上下文。`.dockerignore` 已排除、Dockerfile 有硬拦，出现即说明构建上下文被绕过（如手工 `docker cp`）。删掉重构建。 |
| 页面能开、拆图报「拆图链通道 splitChannel=cloud：任务只解析魔搭 API 拆图条目」 | 部署通道下没有魔搭拆图声明者（部署档案没施加）；或者访客没登录魔搭（cloud 强制访客凭据、`.env` 不回落）。 |
| 拆图报「被多个模型声明」 | 同一角色在同一通道族里被两个模型声明。注意：**本地族 + 魔搭族各一份是合法的**（通道闸先按 adapter 过滤），只有同一族里重复才报错。施加器在构建期已按通道校验，若运行时报这个说明镜像不是这份 Dockerfile 构建的。 |
| `git push` 被拒（non-fast-forward / protected branch） | 空间 `master` 是保护分支，禁 force push。脚本以远端最新提交为父造新提交再快进推（见 1.1 第 5 步）；手工推时同理，别用 `--force`。 |
| 推上去了空间不构建 | first-deploy 锁：去网页点「部署」引导。 |
