/**
 * MOSS layout 词库（单源在后端 config/moss_layout_presets.json，学 manga-studio「漫画方言」的词表结构）：
 * 前端经 GET /api/moss-layout-presets 装载，json 节点面板下拉（风格/形状/边框/机位/气泡）与后端编译拼装共用同一份。
 * 词条 { value 存画布 JSON, label 界面中文, phrase 提示词英文(前端不用) }；扩展/自定义 = 改后端 JSON（热生效）。
 */
import { api } from "../api";

export interface MossLayoutPreset {
  value: string;
  label: string;
  /** 出血格标记（形状词表专用）：出血格不设边框。 */
  bleed?: boolean;
}

export interface MossLayoutPresets {
  styles: MossLayoutPreset[];
  shapes: MossLayoutPreset[];
  frames: MossLayoutPreset[];
  cameras: MossLayoutPreset[];
  bubbles: MossLayoutPreset[];
}

const EMPTY: MossLayoutPresets = { styles: [], shapes: [], frames: [], cameras: [], bubbles: [] };

let presets: MossLayoutPresets = EMPTY;
let loading: Promise<void> | null = null;

/** 启动时装载词库（幂等）。失败保留空目录并清缓存，下次调用可重试。 */
export function loadMossLayoutPresets(): Promise<void> {
  loading ??= api<MossLayoutPresets>("/api/moss-layout-presets")
    .then((r) => {
      presets = { ...EMPTY, ...r };
    })
    .catch((e) => {
      console.error("moss layout presets load failed", e);
      loading = null;
    });
  return loading;
}

/** 已装载的词库组；未装载时为空数组（下拉属用户交互，触发时装载早已完成）。 */
export function mossLayoutPresets(): MossLayoutPresets {
  return presets;
}
