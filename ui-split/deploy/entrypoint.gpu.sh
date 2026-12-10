#!/bin/bash
# GPU 容器入口：容器启动时从 ModelScope hub 拉模型/LoRA（镜像保持小体积），然后起 uvicorn。
# 已存在的产物跳过下载（创空间重启复用数据卷，冷启动才花下载时间）。

set -euo pipefail

echo "[entrypoint] HF_ENDPOINT=$HF_ENDPOINT MODEL_ID=$MODEL_ID"

mkdir -p "$MODEL_DIR" "$LORA_DIR"

# ── 主模型（缺 QwenImage21* 管线的 diffusers 版本在 requirements 注释里给了主干改装口径） ──
if [ -z "$(ls -A "$MODEL_DIR" 2>/dev/null)" ]; then
  echo "[entrypoint] downloading model $MODEL_ID -> $MODEL_DIR"
  modelscope download --model "$MODEL_ID" --local_dir "$MODEL_DIR"
else
  echo "[entrypoint] model already present, skip download"
fi
export MODEL_DIR   # app.py 优先用本地目录装载

# ── v9 双 LoRA：从 owner 的**私有** ModelScope 仓库拉取（需 GPU 空间环境变量 MODELSCOPE_TOKEN，
#    owner 在魔搭「访问令牌」页生成；容器启动下载到数据卷，重启复用不重复下载）。
#    未配置 LORA_REPO = 服务降级启动（不挂 LoRA，/health 的 lora 字段为空）。
#    文件名表跟 LORA_FILES（逗号分隔，qwen_runner.py 读同一变量）；缺省 = 两个 v9 档。
if [ -n "${LORA_REPO:-}" ]; then
  IFS=',' read -r -a LORA_NAMES <<< "${LORA_FILES:-qwen21_extract_v9_s1000.safetensors,qwen21_extract_v9_s1500.safetensors}"
  # 只要第一个文件缺席就整组重拉（同批产物，部分存在说明上次没下完）。
  if [ ! -e "$LORA_DIR/${LORA_NAMES[0]}" ]; then
    echo "[entrypoint] downloading loras from $LORA_REPO -> $LORA_DIR: ${LORA_NAMES[*]}"
    modelscope download --model "$LORA_REPO" \
      --include "${LORA_NAMES[@]}" \
      --local_dir "$LORA_DIR"
  else
    echo "[entrypoint] loras already present, skip download"
  fi
else
  echo "[entrypoint] WARNING: LORA_REPO 未配置——抠图链不挂 LoRA（降级启动）"
fi

exec uvicorn app:app --host 0.0.0.0 --port "${PORT:-7860}"
