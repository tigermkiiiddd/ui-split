#!/usr/bin/env bash
# push-space.sh — 把 ui-split 产品本体（A 空间 · CPU）组装并推送到魔搭创空间仓库。
#
# 为什么用脚本：手工 cp -r 组装空间树漏过 shared/（ui-split/server 的 ProjectReference 指向它，
# 少了 dotnet publish 直接炸）。所以组装一律从 **git 提交** 导出（git archive）——工作区里的
# 未提交改动、bin/obj/node_modules 等构建产物天然进不来；空间根特有的文件由脚本补齐并自检，
# 缺一即退出，不留半套树。
#
# 用法（Git Bash，仓库内任意目录）：
#   bash ui-split/deploy/push-space.sh --dry-run   # 只组装 + 自检 + 本地提交，不联网不推送
#   bash ui-split/deploy/push-space.sh             # 组装 + 自检 + 在远端 master 上接一个新提交并推送（快进，不强推）
#
# 参数：
#   --dry-run          只做组装与自检（不联网；本地仍会 init/commit 以验证树干净）
#   --stage-dir DIR    staging 目录（默认 mktemp 临时目录；给定目录必须为空且不在主仓库内）
#   --ref REF          源提交（默认 HEAD）
#   --repo-url URL     空间仓库地址（默认 https://www.modelscope.cn/studios/tigermkiii/ui-split-app.git）
#   --branch NAME      空间仓库分支（默认 master）
#   -m, --message MSG  提交说明（默认带源提交短 sha）
#   -h, --help         看用法
#
# 凭证：~/.modelscope/credentials/git_token（可用 SPACE_TOKEN_FILE 覆盖）。
# 只在本进程内拼进带凭据的 URL 传给 git（魔搭只认这种形式，credential.helper 会被当匿名拒绝）；
# 不写进 remote 配置、仓库文件，git 的报错输出会自动去掉 URL 里的凭据。
#
# 推送口径：空间 master 是保护分支（禁 force push），所以每次都在远端最新提交上接一个新提交，
# 新提交的树 = 本次组装的树（整棵替换）。源仓库删掉的文件在空间里同步消失，不靠合并。
#
# B 空间（GPU 推理层）仓库布局不同（gpu-server/ 摊在根上），不在本脚本范围内，见 SPACE_PUSH.md 第二节。
set -euo pipefail

REPO_URL_DEFAULT="https://www.modelscope.cn/studios/tigermkiii/ui-split-app.git"
BRANCH_DEFAULT="master"
REF_DEFAULT="HEAD"
TOKEN_FILE_DEFAULT="${HOME}/.modelscope/credentials/git_token"

SPACE_REPO_URL="${SPACE_REPO_URL:-$REPO_URL_DEFAULT}"
SPACE_BRANCH="${SPACE_BRANCH:-$BRANCH_DEFAULT}"
SPACE_REF="${SPACE_REF:-$REF_DEFAULT}"
SPACE_TOKEN_FILE="${SPACE_TOKEN_FILE:-$TOKEN_FILE_DEFAULT}"
STAGE_DIR="${SPACE_STAGE_DIR:-}"
COMMIT_MSG=""
DRY_RUN=0

die() { echo "错误: $*" >&2; exit 1; }

usage() {
  cat <<'EOF'
push-space.sh — 组装 ui-split 空间树（A 空间 · CPU）并推送

  bash ui-split/deploy/push-space.sh --dry-run   只组装 + 自检 + 打印树，不推送
  bash ui-split/deploy/push-space.sh             组装 + 自检 + 在远端 master 上接新提交并推送

参数:
  --dry-run          只做组装、自检与本地提交（不联网）
  --stage-dir DIR    staging 目录（默认 mktemp；给定目录必须为空且不在主仓库内）
  --ref REF          源提交（默认 HEAD）
  --repo-url URL     空间仓库地址（默认 tigermkiii/ui-split-app）
  --branch NAME      空间分支（默认 master）
  -m, --message MSG  提交说明
  -h, --help         本帮助

环境变量: SPACE_REPO_URL / SPACE_BRANCH / SPACE_REF / SPACE_STAGE_DIR / SPACE_TOKEN_FILE
凭证文件: ~/.modelscope/credentials/git_token
EOF
}

while [ $# -gt 0 ]; do
  case "$1" in
    --dry-run)      DRY_RUN=1 ;;
    --stage-dir)    STAGE_DIR="${2:?--stage-dir 需要一个目录参数}"; shift ;;
    --ref)          SPACE_REF="${2:?--ref 需要一个提交参数}"; shift ;;
    --repo-url)     SPACE_REPO_URL="${2:?--repo-url 需要一个 URL 参数}"; shift ;;
    --branch)       SPACE_BRANCH="${2:?--branch 需要一个分支名}"; shift ;;
    -m|--message)   COMMIT_MSG="${2:?-m/--message 需要一段提交说明}"; shift ;;
    -h|--help)      usage; exit 0 ;;
    *)              die "未知参数: $1（--help 看用法）" ;;
  esac
  shift
done

command -v git >/dev/null 2>&1 || die "找不到 git（请在 Git Bash 里跑）"
command -v tar >/dev/null 2>&1 || die "找不到 tar（Git Bash 自带）"

# ---- 源仓库与源提交 ----
REPO_ROOT="$(git rev-parse --show-toplevel 2>/dev/null)" || die "当前目录不在 git 仓库里"
cd "$REPO_ROOT"
REPO_ROOT="$(pwd -P)"

git rev-parse --verify -q "${SPACE_REF}^{commit}" >/dev/null || die "源提交不存在: $SPACE_REF"
SRC_SHA="$(git rev-parse --short=12 "${SPACE_REF}")"
[ -n "$COMMIT_MSG" ] || COMMIT_MSG="deploy(ui-split): 空间树 @ ${SRC_SHA}（push-space.sh 组装）"

for p in ui-split shared/UiSplitPixels LICENSE; do
  git cat-file -e "${SPACE_REF}:${p}" 2>/dev/null \
    || die "源提交 ${SPACE_REF} 里缺少 ${p}（导出清单不完整）"
done
for p in ui-split/README.md ui-split/deploy/Dockerfile ui-split/deploy/Dockerfile.dockerignore; do
  git cat-file -e "${SPACE_REF}:${p}" 2>/dev/null \
    || die "源提交 ${SPACE_REF} 里缺少 ${p}（空间树必要文件）"
done

echo "== 源提交 ${SPACE_REF} (${SRC_SHA})"
echo "== 目标    ${SPACE_REPO_URL} 分支 ${SPACE_BRANCH}$([ "$DRY_RUN" -eq 1 ] && echo '（dry-run，不推送）')"

# 工作区脏改动不进本次推送（这是 git archive 的设计收益，但要让人看见）
DIRTY="$(git status --porcelain -- ui-split shared/UiSplitPixels LICENSE || true)"
if [ -n "$DIRTY" ]; then
  echo
  echo "注意：以下未提交改动【不会】进入空间树（脚本只从 git 提交取内容，先 commit 再推才会带上）："
  printf '%s\n' "$DIRTY" | sed 's/^/    /'
fi

# ---- staging 目录 ----
if [ -n "$STAGE_DIR" ]; then
  mkdir -p "$STAGE_DIR"
  STAGE_DIR="$(cd "$STAGE_DIR" && pwd -P)"
  case "$STAGE_DIR" in
    "$REPO_ROOT"|"$REPO_ROOT"/*) die "staging 目录不能放在主仓库里（会被主仓库 git 跟踪）: $STAGE_DIR" ;;
  esac
  if [ -n "$(ls -A "$STAGE_DIR" 2>/dev/null)" ]; then
    die "staging 目录非空: $STAGE_DIR（换一个路径，或先手动删掉）"
  fi
else
  STAGE_DIR="$(mktemp -d "${TMPDIR:-/tmp}/ui-split-space.XXXXXX")"
fi

# ---- 1) 从 git 提交导出（不碰工作区）----
echo
echo "[1/5] git archive ${SPACE_REF} → ui-split/ + shared/UiSplitPixels/ + LICENSE"
git archive --format=tar "$SPACE_REF" ui-split shared/UiSplitPixels LICENSE \
  | tar -xf - -C "$STAGE_DIR"

# 不参与 A 空间构建的子树：测试不进镜像；gpu-server 是 B 空间（GPU）的 Python 层，另推；comfyui_nodes 是 ComfyUI 节点包，不进 A 空间。
rm -rf "$STAGE_DIR/ui-split/tests" "$STAGE_DIR/ui-split/gpu-server" "$STAGE_DIR/ui-split/comfyui_nodes"

# ---- 2) 补空间根特有文件 ----
echo "[2/5] 补空间根文件（Dockerfile / .dockerignore / README.md / LICENSE）"
cp -f "$STAGE_DIR/ui-split/deploy/Dockerfile"            "$STAGE_DIR/Dockerfile"
cp -f "$STAGE_DIR/ui-split/deploy/Dockerfile.dockerignore" "$STAGE_DIR/.dockerignore"
# 空间根 README 必须带 yaml 头（sdk: docker + app_port: 7860），否则平台不按 Docker SDK 起
cp -f "$STAGE_DIR/ui-split/README.md"                    "$STAGE_DIR/README.md"
# AGPL 许可全文随附在空间根（git archive 只带了仓库根那份 LICENSE）。
# 正文是原样拷贝、不作改写：README 里的 [LICENSE](../LICENSE) 从 ui-split/ 看正好指向它；
# 根 README 是同文副本，那处链接会出界（纯展示链接，不影响构建与许可本身）。

# ---- 3) 自检（缺一即退出）----
echo "[3/5] 自检"
FAILED=0
ok()  { echo "  [ok]   $*"; }
bad() { echo "  [FAIL] $*" >&2; FAILED=$((FAILED + 1)); }

require_file() { # <相对路径> <为什么需要>
  if [ -f "$STAGE_DIR/$1" ]; then ok "存在 $1"; else bad "缺少 $1 —— $2"; fi
}
require_glob() { # <glob> <为什么需要>
  if compgen -G "$STAGE_DIR/$1" >/dev/null; then ok "存在 $1"; else bad "缺少 $1 —— $2"; fi
}
require_grep() { # <相对路径> <字面量> <为什么需要>
  if [ -f "$STAGE_DIR/$1" ] && grep -q -- "$2" "$STAGE_DIR/$1"; then
    ok "$1 含 \"$2\""
  else
    bad "$1 缺少 \"$2\" —— $3"
  fi
}
# 后端构建链（Dockerfile 的 server 阶段 COPY 这些路径）
require_glob 'shared/UiSplitPixels/*.csproj' 'ui-split/server 的 ProjectReference 目标，漏了 dotnet publish 必炸'
require_file 'ui-split/server/UiSplitServer.csproj' '后端构建入口'
require_file 'ui-split/settings.json' '前端 @repo-root 几何常量，Dockerfile 单独 COPY 到 /settings.json'
# 前端构建链
require_file 'ui-split/web/package.json' '前端构建入口'
require_file 'ui-split/web/package-lock.json' 'npm 依赖锁定'
# 模型清单单源（本地单用户版：无部署档案施加阶段，config/ 原样进镜像）
require_file 'ui-split/config/providers.json' '模型清单单源'
# 空间根文件
require_file 'Dockerfile' 'Docker SDK 构建入口'
require_grep 'Dockerfile' 'COPY shared/' '构建上下文必须包含 monorepo 公共层'
require_file '.dockerignore' '构建上下文排除规则'
require_grep 'README.md' 'sdk: docker' '空间 README yaml 头，缺了平台不按 Docker SDK 构建'
require_grep 'README.md' 'app_port: 7860' '空间 README yaml 头，缺了端口不对'

# 禁止混入的构建产物 / 私有配置
FORBIDDEN="$(
  find "$STAGE_DIR" -path "$STAGE_DIR/.git" -prune -o \
    \( -type d \( -name bin -o -name obj -o -name node_modules -o -name .gen -o -name www -o -name __pycache__ \) -print \) -o \
    \( -type f \( -name providers.local.json -o -name .env \) -print \) \
  | sed "s|^$STAGE_DIR/||" | sort
)"
if [ -z "$FORBIDDEN" ]; then
  ok '无 bin/ obj/ node_modules/ .gen/ www/ __pycache__/ providers.local.json .env'
else
  while IFS= read -r p; do bad "禁止路径混入: $p"; done <<< "$FORBIDDEN"
fi

if [ "$FAILED" -ne 0 ]; then
  echo >&2
  die "自检失败 ${FAILED} 项，未推送。staging 保留在: $STAGE_DIR"
fi
ok "自检全部通过"

# ---- 组装结果一览 ----
echo
echo "== 组装结果（前两层；共 $(find "$STAGE_DIR" -path "$STAGE_DIR/.git" -prune -o -type f -print | wc -l | tr -d ' ') 个文件）=="
( cd "$STAGE_DIR" && find . -maxdepth 2 -path ./.git -prune -o -print | sort )

# ---- 4) 本地提交 ----
echo
echo "[4/5] 本地提交（分支 ${SPACE_BRANCH}）"
git -C "$STAGE_DIR" init -q -b "$SPACE_BRANCH"
git -C "$STAGE_DIR" config core.autocrlf false
if [ -z "$(git -C "$STAGE_DIR" config user.email || true)" ]; then
  git -C "$STAGE_DIR" config user.name "ui-split-push"
  git -C "$STAGE_DIR" config user.email "ui-split-push@local"
fi
git -C "$STAGE_DIR" add -A
git -C "$STAGE_DIR" commit -q -m "$COMMIT_MSG"
STAGE_SHA="$(git -C "$STAGE_DIR" rev-parse --short=12 HEAD)"
echo "  commit ${STAGE_SHA}  ${COMMIT_MSG}"

if [ "$DRY_RUN" -eq 1 ]; then
  echo
  echo "[dry-run] 组装与自检通过，未推送。"
  echo "  staging: $STAGE_DIR"
  echo "  目标:    $SPACE_REPO_URL ($SPACE_BRANCH)"
  exit 0
fi

# ---- 5) 推送 ----
echo
echo "[5/5] 推送"
[ -f "$SPACE_TOKEN_FILE" ] || die "缺凭证文件: $SPACE_TOKEN_FILE（魔搭 token，或设 SPACE_TOKEN_FILE 指到别处）"
TOKEN="$(tr -d '[:space:]' < "$SPACE_TOKEN_FILE")"
[ -n "$TOKEN" ] || die "凭证文件是空的: $SPACE_TOKEN_FILE"

# token 走带凭据的 URL 形式（https://oauth2:<token>@host/...）——这是魔搭 GitLab 认的方式。
# credential.helper 注入的 oauth2/password 会被判成匿名身份，force push 到保护分支时被拒
# （实测：「GitLab: You are not allowed to force push code to a protected branch」）。
# AUTH_URL 只在本次 shell 内存里，不写进 remote（remote 恒为干净 URL）。
AUTH_URL="$(printf '%s' "$SPACE_REPO_URL" | sed -E "s#^(https://)([^/]+)/#\\1oauth2:${TOKEN}@\\2/#")"
[ -n "$AUTH_URL" ] || die "无法从 SPACE_REPO_URL 构造认证地址: $SPACE_REPO_URL"

git -C "$STAGE_DIR" remote add origin "$SPACE_REPO_URL" 2>/dev/null \
  || git -C "$STAGE_DIR" remote set-url origin "$SPACE_REPO_URL"

echo "  远端当前分支:"
GIT_TERMINAL_PROMPT=0 git -C "$STAGE_DIR" -c credential.helper= ls-remote --heads "$AUTH_URL" \
  || die "无法访问空间仓库（检查仓库地址 / token / 代理）: $SPACE_REPO_URL"

# master 是保护分支（禁 force push，实测「You are not allowed to force push code to a protected branch」）：
# 以远端最新提交为父、本次组装的树为内容造一个提交，普通快进推送。不做 merge——merge 会把只在远端的
# 文件（早年手工拷进去的 user_prefs.json 之类）一直留着，源仓库删了的东西永远删不掉。
GIT_TERMINAL_PROMPT=0 git -C "$STAGE_DIR" -c credential.helper= fetch -q "$AUTH_URL" "$SPACE_BRANCH" \
  || die "拉取远端分支失败: $SPACE_BRANCH"
OUR_TREE="$(git -C "$STAGE_DIR" rev-parse 'HEAD^{tree}')"
if [ "$OUR_TREE" = "$(git -C "$STAGE_DIR" rev-parse 'FETCH_HEAD^{tree}')" ]; then
  echo "空间仓库已经是这棵树（源 ${SRC_SHA}），无需推送。"
  exit 0
fi
echo "  与远端相比的变更:"
git -C "$STAGE_DIR" diff --stat FETCH_HEAD HEAD | tail -1 | sed 's/^/    /'
NEW_SHA="$(git -C "$STAGE_DIR" commit-tree "$OUR_TREE" -p FETCH_HEAD -m "$COMMIT_MSG")"

GIT_TERMINAL_PROMPT=0 git -C "$STAGE_DIR" -c credential.helper= push -q "$AUTH_URL" "${NEW_SHA}:refs/heads/${SPACE_BRANCH}" \
  || die "推送失败（staging 保留在 $STAGE_DIR，可进去手工排查）"

echo
echo "推送完成：${SPACE_REPO_URL} (${SPACE_BRANCH}) ← ${SRC_SHA}"
echo "staging: $STAGE_DIR"
echo "下一步：魔搭会自动开始发布（约 10 分钟），到空间网页看发布状态与日志。"
