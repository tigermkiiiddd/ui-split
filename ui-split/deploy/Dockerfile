# ui-split Docker 镜像（多阶段：web 构建 → .NET 构建 → 运行时）。
# 本地单用户版（2026-12-10 拆除登录/云通道）：镜像不再有部署配置档案施加阶段
# （providers.deploy.json / apply-deploy-profile.mjs 已随 splitChannel 机制退役），
# config/ 直接取仓库那份。注意：本地拆层通道指向 127.0.0.1 的 ComfyUI，容器里没有——
# 镜像内只有文本模型（.env key）可用，拆层仍以本机运行为准。
# 构建上下文 = 仓库根（shared/UiSplitPixels 是 monorepo 公共层，不在 ui-split/ 里——
# 上下文给 ui-split/ 会 COPY 不到，构建必炸）：
#   docker build -f ui-split/deploy/Dockerfile <仓库根>
# 空间配置：README.md 顶部声明 sdk: docker + app_port: 7860。
# 构建上下文排除项见同目录 Dockerfile.dockerignore（Docker 23+ 认 <Dockerfile>.dockerignore）。

# ---- 阶段 1：前端构建 ----
FROM node:20-bookworm-slim AS web
WORKDIR /build
COPY ui-split/web/package.json ui-split/web/package-lock.json* ./
RUN npm install --no-audit --no-fund
COPY ui-split/web/ ./
# settings.ts 经 @repo-root 别名（=构建目录上级）引 settings.json——放到位
COPY ui-split/settings.json /settings.json
# 产物落在 /build/../www（vite outDir ../www）
RUN npm run build

# ---- 阶段 2：后端构建（linux-x64）----
# libSkiaSharp.so 来自 csproj 里的 SkiaSharp.NativeAssets.Linux 包——光靠 -r linux-x64 不会带出来（主包不含 Linux 原生库）。
# 下面的自检锁住它：缺了就构建失败，不再等到运行时才炸。
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS server
WORKDIR /build
COPY shared/ ./shared/
COPY ui-split/server/ ./ui-split/server/
RUN dotnet publish ui-split/server/UiSplitServer.csproj -c Release -r linux-x64 --self-contained false -o /out
RUN test -f /out/libSkiaSharp.so || { echo "ERROR: 发布产物缺 libSkiaSharp.so（SkiaSharp.NativeAssets.Linux 没引用上）" >&2; exit 1; }

# ---- 阶段 3：运行时 ----
# fonts-noto-cjk：TextRender 渲染中文文本层需要的系统字体（用户也可经 /api/fonts 上传自己的字体）。
# libfontconfig1：libSkiaSharp.so 的运行时依赖（缺了同样 DllNotFound）。
FROM mcr.microsoft.com/dotnet/aspnet:8.0
RUN apt-get update && apt-get install -y --no-install-recommends fonts-noto-cjk libfontconfig1 && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=server /out ./
COPY --from=web /build/../www ./www
# config 单源 = 仓库那份（providers.local.json 私有覆盖绝不进镜像：它一旦在镜像里，
# 服务端 LoadDoc 会优先读它，把仓库配置整份顶掉。.dockerignore 已排除）。
COPY ui-split/config/ ./config/
# 内置演示项目（散文件目录，供首屏「加载演示项目」使用）
COPY ui-split/demo/ ./demo/
# 原生依赖自检：在最终运行镜像里真的加载一次 SkiaSharp（libSkiaSharp.so + libfontconfig）；不过 = 构建失败。
RUN ["dotnet", "ui-split-server.dll", "--selftest"]
# 数据（SQLite + 素材）落在 /app/.gen；容器重建即丢，持久化靠空间数据卷挂载（见 README）。
ENV PORT=7860
EXPOSE 7860
ENTRYPOINT ["dotnet", "ui-split-server.dll", "--listen", "0.0.0.0"]
