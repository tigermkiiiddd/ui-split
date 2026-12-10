/**
 * MOSS 结构化版面（LayoutDoc）的内存模型与纯函数（可视化编辑器的数据层）。
 *
 * 与后端 `MossLayoutDoc` 1:1 对齐（camelCase，左上原点像素空间，唯一几何表示 `rect: { x, y, w, h }`）：
 * - 元素按稳定 `id`（`m01`…）寻址，新建自动分配不冲突编号，编辑/移动/调层序全程保留；
 * - 不含下游协议样板字段，下游 MOSS 机械翻译归后端 `MossLayoutTranslator` 单源；
 * - 画布尺寸只有一个来源：`canvasSizeOf(aspect, size)`，JSON 顶层的 `width`/`height` 恒等于它。
 */

import { fmt, msg } from "../i18n/messages";

/** 画幅比例 "16:9" → 1.777…。 */
function parseAspectRatio(aspect: string | undefined): number {
  if (!aspect) return 1;
  const parts = aspect.split(":");
  if (parts.length !== 2) return 1;
  const aw = Number(parts[0]);
  const ah = Number(parts[1]);
  return aw > 0 && ah > 0 ? aw / ah : 1;
}

/** 无画布信息时的兜底空间（单测）。正常路径一律由 `canvasSizeOf` 或文档声明给出。 */
export const NORM_BASE = 1024;

/** 像素档位：1MP = 1024²（与后端 MegapixelArea 同口径）。 */
export const SIZE_TIERS: { label: string; px: number }[] = [
  { label: "1MP", px: 1048576 },
  { label: "2MP", px: 2097152 },
  { label: "3MP", px: 3145728 },
  { label: "4MP", px: 4194304 },
];

/** 画布宽高对齐倍数（MOSS 官方要求 16 的正整数倍）。 */
export const CANVAS_MULTIPLE = 16;

const snapDownTo = (v: number, m: number) => Math.max(m, Math.floor(v / m) * m);

/**
 * 画布尺寸的唯一算法：比例 × 档位 → 像素。
 * 编辑器空间、JSON 的 width/height、编译目标尺寸全部由它派生，不允许各自再算一份。
 */
export function canvasSizeOf(aspect: string | undefined, sizeLabel: string | undefined): { w: number; h: number } {
  const tier = SIZE_TIERS.find((t) => t.label === sizeLabel) ?? SIZE_TIERS[0];
  const ratio = parseAspectRatio(aspect);
  return {
    w: snapDownTo(Math.sqrt(tier.px * ratio), CANVAS_MULTIPLE),
    h: snapDownTo(Math.sqrt(tier.px / ratio), CANVAS_MULTIPLE),
  };
}

export interface LayoutRect {
  x: number;
  y: number;
  w: number;
  h: number;
}

export interface LayoutSummary {
  caption: string;
  meta?: string[];
  canvas?: string;
  palette?: string[];
}

export type LayoutLabel = "object" | "character" | "text";

export interface LayoutItem {
  /** 稳定寻址 id（如 m01…），新建时自动分配唯一编号，编辑/移动/调层序全程保留。 */
  id: string;
  label: "object" | "character" | "text";
  caption: string;
  rect: LayoutRect;
  text?: string;
  tags?: string[];
  palette?: string[];
  /** 中文备注（只给人看，显示在框上，不进提示词）。 */
  note?: string;
  /** 编辑器预览字号（px，仅预览不进提示词；缺省=框高自适应）。 */
  size?: number;
  /** 字体（下拉 token：sans-serif/serif/…/自定义词）。后端翻译时拼进 caption。 */
  font?: string;
  /** 编辑器中间层类型标记（"panel"=分格格）。 */
  role?: string;
  /** 分格形状（词库 value；漫画分镜用）。 */
  shape?: string;
  /** 边框（词库 value）。 */
  frame?: string;
  /** 机位/景别（词库 value）。 */
  camera?: string;
  /** 气泡类型（词库 value，字块用）。 */
  bubble?: string;
  /** 角色胶囊（仅 "character" 人物框有效）。 */
  character?: string;
  /** 角色代号标签。 */
  characterTag?: string;
}

export interface LayoutDoc {
  width: number;
  height: number;
  summary: LayoutSummary;
  items: LayoutItem[];
  /** 整页画风（词库 value）。 */
  style?: string;
  /** 气泡文字排版（缺省=竖排，false=横排）。 */
  vertical?: boolean;
  /** 画面涉及的角色清单。 */
  characters?: string[];
}

export type ParsedDoc =
  | {
      doc: LayoutDoc;
      foreign: false;
    }
  | {
      doc: null;
      /** 结构不是合法的结构化 MOSS LayoutDoc（缺 summary / items / rect）。 */
      foreign: true;
    };

export function isLayoutRect(v: unknown): v is LayoutRect {
  if (!v || typeof v !== "object" || Array.isArray(v)) return false;
  const r = v as Record<string, unknown>;
  return (
    typeof r.x === "number" && Number.isFinite(r.x) &&
    typeof r.y === "number" && Number.isFinite(r.y) &&
    typeof r.w === "number" && Number.isFinite(r.w) &&
    typeof r.h === "number" && Number.isFinite(r.h)
  );
}

function isPlainObject(v: unknown): v is Record<string, unknown> {
  return Boolean(v) && typeof v === "object" && !Array.isArray(v);
}

function parseLabel(v: unknown): LayoutLabel {
  return v === "character" || v === "text" || v === "object" ? v : "object";
}

function stringList(v: unknown): string[] | undefined {
  if (!Array.isArray(v)) return undefined;
  return v.filter((x): x is string => typeof x === "string");
}

/** 为新建元素分配不冲突的稳定 id（m01, m02, ...；取已有 mNN 最大编号 + 1，绝不复撞）。 */
export function nextItemId(items: readonly { id?: string }[] = []): string {
  const used = new Set<string>();
  let max = 0;
  for (const it of items) {
    const id = typeof it.id === "string" ? it.id.trim() : "";
    if (!id) continue;
    used.add(id);
    const m = /^m(\d+)$/i.exec(id);
    if (m) {
      const n = Number(m[1]);
      if (Number.isFinite(n) && n > max) max = n;
    }
  }
  let n = max + 1;
  while (used.has(`m${String(n).padStart(2, "0")}`)) n += 1;
  return `m${String(n).padStart(2, "0")}`;
}

/** 比例切换时把 rect 按新旧画布等比重映射（相对构图不变，坐标永远落在新空间内）。 */
export function rescaleBoxes(
  items: LayoutItem[], from: { w: number; h: number }, to: { w: number; h: number },
): LayoutItem[] {
  if (!(from.w > 0 && from.h > 0)) return items;
  const sx = to.w / from.w;
  const sy = to.h / from.h;
  if (sx === 1 && sy === 1) return items;
  return items.map((it) => {
    const r = it.rect;
    if (!isLayoutRect(r)) return it;
    return {
      ...it,
      rect: {
        x: Math.round(r.x * sx),
        y: Math.round(r.y * sy),
        w: Math.round(r.w * sx),
        h: Math.round(r.h * sy),
      },
      // 预览字号同为画布坐标，跟着 y 方向缩放（缺省=框高自适应，不动）
      ...(typeof it.size === "number" ? { size: Math.max(8, Math.round(it.size * sy)) } : {}),
    };
  });
}

/**
 * 编辑器中间层判定：是否分格格。
 * 显式 role="panel"（格类型）或 object + 形状字段都算——两条入口同一语义。
 */
export function isPanelItem(it: LayoutItem): boolean {
  if (it.role === "panel") return true;
  return it.label === "object" && (it.shape ?? "").trim() !== "";
}

export function parseLayoutDoc(
  text: string,
  /**
   * 画布真实尺寸（= `canvasSizeOf(aspect, size)`）。
   * 给了就以它为准把 rect 重映射进这个空间；没给才用文案声明的 width/height。
   */
  canvas?: { w: number; h: number },
): { parsed?: ParsedDoc; error?: string } {
  if (!text.trim()) return { error: msg().editors.jsonNode.parse.empty };
  let raw: unknown;
  try {
    raw = JSON.parse(text);
  } catch (e) {
    return { error: String((e as Error)?.message ?? e) };
  }
  if (!isPlainObject(raw)) return { error: msg().editors.jsonNode.parse.notObject };
  if (!isPlainObject(raw.summary) || !Array.isArray(raw.items)) {
    return { parsed: { doc: null, foreign: true } };
  }

  const rawWidth = typeof raw.width === "number" && Number.isFinite(raw.width) && raw.width > 0 ? raw.width : 0;
  const rawHeight = typeof raw.height === "number" && Number.isFinite(raw.height) && raw.height > 0 ? raw.height : 0;
  const dstW = canvas?.w ?? (rawWidth > 0 ? Math.round(rawWidth) : NORM_BASE);
  const dstH = canvas?.h ?? (rawHeight > 0 ? Math.round(rawHeight) : NORM_BASE);
  const srcW = rawWidth > 0 ? rawWidth : dstW;
  const srcH = rawHeight > 0 ? rawHeight : dstH;
  const sx = srcW > 0 ? dstW / srcW : 1;
  const sy = srcH > 0 ? dstH / srcH : 1;
  const needsScale = sx !== 1 || sy !== 1;

  // 先收集全部已有 id，确保为缺 id 条目补号时绝不与后面的已有 id 冲突
  const seenIds: { id?: string }[] = [];
  for (const entry of raw.items) {
    if (isPlainObject(entry) && typeof entry.id === "string" && entry.id.trim()) {
      seenIds.push({ id: entry.id.trim() });
    }
  }

  const items: LayoutItem[] = [];
  for (const entry of raw.items) {
    if (!isPlainObject(entry) || !isLayoutRect(entry.rect)) {
      return { parsed: { doc: null, foreign: true } };
    }
    const existingId = typeof entry.id === "string" ? entry.id.trim() : "";
    const id = existingId || nextItemId(seenIds);
    if (!existingId) seenIds.push({ id });

    const rect: LayoutRect = needsScale
      ? {
          x: Math.round(entry.rect.x * sx),
          y: Math.round(entry.rect.y * sy),
          w: Math.round(entry.rect.w * sx),
          h: Math.round(entry.rect.h * sy),
        }
      : {
          x: entry.rect.x,
          y: entry.rect.y,
          w: entry.rect.w,
          h: entry.rect.h,
        };

    const item: LayoutItem = {
      id,
      label: parseLabel(entry.label),
      caption: typeof entry.caption === "string" ? entry.caption : "",
      rect,
    };
    if (typeof entry.text === "string") item.text = entry.text;
    const tags = stringList(entry.tags);
    if (tags) item.tags = tags;
    const palette = stringList(entry.palette);
    if (palette) item.palette = palette;
    if (typeof entry.note === "string") item.note = entry.note;
    if (typeof entry.size === "number" && Number.isFinite(entry.size)) {
      item.size = needsScale ? Math.max(8, Math.round(entry.size * sy)) : entry.size;
    }
    if (typeof entry.font === "string") item.font = entry.font;
    if (typeof entry.role === "string") item.role = entry.role;
    if (typeof entry.shape === "string") item.shape = entry.shape;
    if (typeof entry.frame === "string") item.frame = entry.frame;
    if (typeof entry.camera === "string") item.camera = entry.camera;
    if (typeof entry.bubble === "string") item.bubble = entry.bubble;
    if (typeof entry.character === "string") item.character = entry.character;
    if (typeof entry.characterTag === "string") item.characterTag = entry.characterTag;
    items.push(item);
  }

  const summary: LayoutSummary = {
    caption: typeof raw.summary.caption === "string" ? raw.summary.caption : "",
  };
  const meta = stringList(raw.summary.meta);
  if (meta) summary.meta = meta;
  if (typeof raw.summary.canvas === "string") summary.canvas = raw.summary.canvas;
  const summaryPalette = stringList(raw.summary.palette);
  if (summaryPalette) summary.palette = summaryPalette;

  const doc: LayoutDoc = {
    width: dstW,
    height: dstH,
    summary,
    items,
  };
  if (typeof raw.style === "string") doc.style = raw.style;
  if (typeof raw.vertical === "boolean") doc.vertical = raw.vertical;
  const characters = stringList(raw.characters);
  if (characters) doc.characters = characters;

  return { parsed: { doc, foreign: false } };
}

export function serializeDoc(doc: LayoutDoc): string {
  return JSON.stringify(doc, null, 2);
}

const MIN_SIZE = 8;

/** 归一个 rect：容忍负宽高翻转、夹在画布内、最小尺寸。返回 null 表示画布本身非法。 */
export function clampRect(rect: LayoutRect, w = NORM_BASE, h = NORM_BASE): LayoutRect | null {
  if (!(w > 0) || !(h > 0)) return null;
  let x1 = Math.round(rect.x);
  let y1 = Math.round(rect.y);
  let x2 = Math.round(rect.x + rect.w);
  let y2 = Math.round(rect.y + rect.h);
  if (x2 < x1) [x1, x2] = [x2, x1];
  if (y2 < y1) [y1, y2] = [y2, y1];
  x1 = Math.max(0, Math.min(x1, w - MIN_SIZE));
  y1 = Math.max(0, Math.min(y1, h - MIN_SIZE));
  x2 = Math.max(x1 + MIN_SIZE, Math.min(x2, w));
  y2 = Math.max(y1 + MIN_SIZE, Math.min(y2, h));
  return { x: x1, y: y1, w: x2 - x1, h: y2 - y1 };
}

/** 移动钳位：保持宽高不被画布边界压扁，只把左上角夹进 [0..w-rw, 0..h-rh]。 */
export function clampMoveRect(rect: LayoutRect, w = NORM_BASE, h = NORM_BASE): LayoutRect | null {
  if (!(w > 0) || !(h > 0)) return null;
  const rw = Math.max(MIN_SIZE, Math.min(Math.round(Math.abs(rect.w)), w));
  const rh = Math.max(MIN_SIZE, Math.min(Math.round(Math.abs(rect.h)), h));
  const x = Math.max(0, Math.min(Math.round(rect.x), w - rw));
  const y = Math.max(0, Math.min(Math.round(rect.y), h - rh));
  return { x, y, w: rw, h: rh };
}

export function snap16(v: number): number {
  return Math.max(16, Math.round(v / 16) * 16);
}

export function newRect(doc?: Pick<LayoutDoc, "width" | "height">): LayoutRect {
  const w = Number(doc?.width) || NORM_BASE;
  const h = Number(doc?.height) || NORM_BASE;
  return clampRect({ x: w * 0.3, y: h * 0.35, w: w * 0.4, h: h * 0.3 }, w, h)
    ?? { x: 307, y: 358, w: 410, h: 308 };
}

/**
 * 空版面文档（零块草稿）。尺寸必须来自画布设置（`canvasSizeOf`），
 * 这样空文档一建出来 width/height 就和面板比例一致，不留第二套数字。
 */
export function emptyLayoutDoc(w = NORM_BASE, h = NORM_BASE): LayoutDoc {
  return { width: w, height: h, summary: { caption: "" }, items: [] };
}

export function newItem(doc?: LayoutDoc, label: LayoutLabel = "object", rect?: LayoutRect): LayoutItem {
  const item: LayoutItem = {
    id: nextItemId(doc?.items),
    label,
    caption: "",
    rect: rect ? { ...rect } : newRect(doc),
  };
  if (label === "text") item.text = "";
  return item;
}

/** 标签输入解析：空白/中英逗号分隔，滤空（官方口径：3–6 个全小写英文短词，多词用下划线）。 */
export function parseTagsInput(text: string): string[] {
  // i18n-exempt: 逻辑分隔符（同时切分中英文逗号），不是界面文案
  return text.split(/[\s,，]+/).filter(Boolean);
}

/** 色板容量上限：文字块固定两个（第 1=文字色，第 2=底色），其余块 3–5 个。 */
export function paletteCapFor(label?: string): number {
  return label === "text" ? 2 : 5;
}

/* ============ 文字块外观：字号是数字、只管编辑器预览，caption 不写字号字体词 ============ */

/** 字体下拉词表（token 翻译时拼进 caption）；支持自定义词（不在表内即自定义）。 */
export const FONT_STYLES = [
  { key: "sans", token: "sans-serif" },
  { key: "serif", token: "serif" },
  { key: "handwritten", token: "handwritten" },
  { key: "calligraphy", token: "calligraphy" },
  { key: "display", token: "display" },
  { key: "monospace", token: "monospace" },
  { key: "pixel", token: "pixel" },
] as const;

/**
 * 能把整段文字装进框的最大预览字号（画布 px，8–64）：仅预览用数字，不进提示词。
 * 竖排沿框高排、横排沿框宽排，超长时才缩小，不截字。
 */
export function fitTextPx(text: string, boxW: number, boxH: number, vertical: boolean): number {
  const count = Math.max(1, Array.from(text.replace(/\n/g, "")).length);
  const along = (vertical ? boxH : boxW) - 8;
  const across = (vertical ? boxW : boxH) - 8;
  for (let fs = 64; fs > 8; fs--) {
    const perLine = Math.floor(along / fs);
    if (perLine >= 1 && Math.ceil(count / perLine) * fs * 1.2 <= across) return fs;
  }
  return 8;
}

/* ============================== 画布框：类型 / 摘要 / 缩放 / 吸附 ============================== */

export type BoxKind = "panel" | "character" | "text" | "object";

export function boxKind(it: LayoutItem): BoxKind {
  if (isPanelItem(it)) return "panel";
  return it.label === "text" ? "text" : it.label === "character" ? "character" : "object";
}

/** 框上显示的一句话：备注优先，没有就取外观第一分句（完整外观在面板里看）。 */
export function boxSummary(it: LayoutItem): string {
  const note = String(it.note ?? "").trim();
  if (note) return note;
  // i18n-exempt: 逻辑分句符（切出外观第一分句），不是界面文案
  const head = String(it.caption ?? "").trim().split(/[,，.。;；:：\n]/)[0].trim();
  return head.length > 24 ? `${head.slice(0, 24)}…` : head;
}

export type ResizeDir = "n" | "s" | "e" | "w" | "ne" | "nw" | "se" | "sw";

/** 按手柄方向移动对应的边，未涉及的边不动。 */
export function resizeRect(rect: LayoutRect, dir: ResizeDir, dx: number, dy: number): LayoutRect {
  const x1 = dir.includes("w") ? rect.x + dx : rect.x;
  const y1 = dir.includes("n") ? rect.y + dy : rect.y;
  const x2 = dir.includes("e") ? rect.x + rect.w + dx : rect.x + rect.w;
  const y2 = dir.includes("s") ? rect.y + rect.h + dy : rect.y + rect.h;
  return { x: x1, y: y1, w: x2 - x1, h: y2 - y1 };
}

export interface SnapGuide {
  x?: number;
  y?: number;
}

/**
 * 吸附到画布边/中线与其它框的边：移动时整框平移（左右边或中线对齐），缩放时只吸被拖的边。
 * dir=null 表示移动；threshold 是画布坐标下的吸附距离。
 */
export function snapRect(
  rect: LayoutRect, dir: ResizeDir | null, others: readonly LayoutRect[], w: number, h: number, threshold: number,
): { rect: LayoutRect; guides: SnapGuide[] } {
  const axis = (probes: number[], targets: number[]) => {
    let best: { delta: number; line: number } | null = null;
    for (const p of probes) {
      for (const t of targets) {
        if (Math.abs(t - p) <= threshold && (!best || Math.abs(t - p) < Math.abs(best.delta))) {
          best = { delta: t - p, line: t };
        }
      }
    }
    return best;
  };
  const x1 = rect.x;
  const y1 = rect.y;
  const x2 = rect.x + rect.w;
  const y2 = rect.y + rect.h;
  const xs = [0, w / 2, w, ...others.flatMap((r) => [r.x, r.x + r.w])];
  const ys = [0, h / 2, h, ...others.flatMap((r) => [r.y, r.y + r.h])];
  const xProbes = dir === null ? [x1, x2, (x1 + x2) / 2] : dir.includes("w") ? [x1] : dir.includes("e") ? [x2] : [];
  const yProbes = dir === null ? [y1, y2, (y1 + y2) / 2] : dir.includes("n") ? [y1] : dir.includes("s") ? [y2] : [];
  const sx = axis(xProbes, xs);
  const sy = axis(yProbes, ys);
  let nx1 = x1;
  let ny1 = y1;
  let nx2 = x2;
  let ny2 = y2;
  if (sx) {
    if (dir === null || dir.includes("w")) nx1 += sx.delta;
    if (dir === null || dir.includes("e")) nx2 += sx.delta;
  }
  if (sy) {
    if (dir === null || dir.includes("n")) ny1 += sy.delta;
    if (dir === null || dir.includes("s")) ny2 += sy.delta;
  }
  const guides: SnapGuide[] = [];
  if (sx) guides.push({ x: sx.line });
  if (sy) guides.push({ y: sy.line });
  return { rect: { x: nx1, y: ny1, w: nx2 - nx1, h: ny2 - ny1 }, guides };
}

/* ============================== 重叠与前后（canvas-ui §4·五） ============================== */

export interface OverlapPair {
  front: number;
  back: number;
}

/** 重叠对（面积大的视为在前）；排除全画布背景与「整块包住另一块」的包含关系。 */
export function overlapPairs(doc: LayoutDoc): OverlapPair[] {
  const w = Number(doc.width) || 0;
  const h = Number(doc.height) || 0;
  const items = doc.items;
  const pairs: OverlapPair[] = [];
  const isBg = (r: LayoutRect) => r.x <= 0 && r.y <= 0 && r.x + r.w >= w && r.y + r.h >= h;
  for (let i = 0; i < items.length; i++) {
    for (let j = i + 1; j < items.length; j++) {
      const a = items[i].rect;
      const b = items[j].rect;
      if (!isLayoutRect(a) || !isLayoutRect(b)) continue;
      if (isBg(a) || isBg(b)) continue;
      const ix = Math.max(0, Math.min(a.x + a.w, b.x + b.w) - Math.max(a.x, b.x));
      const iy = Math.max(0, Math.min(a.y + a.h, b.y + b.h) - Math.max(a.y, b.y));
      if (ix * iy <= 0) continue;
      const areaA = a.w * a.h;
      const areaB = b.w * b.h;
      if (areaA <= 0 || areaB <= 0) continue;
      // 整块包住另一块（覆盖 ≥95%）：不算重叠对
      const cover = (ix * iy) / Math.min(areaA, areaB);
      if (cover >= 0.95) continue;
      // 面积大的在前
      pairs.push(areaA >= areaB ? { front: i, back: j } : { front: j, back: i });
    }
  }
  return pairs;
}

/** 是否已写过指向 back 的遮挡句（前/后两种句式都算）。 */
export function hasOcclusion(item: LayoutItem | undefined, backNo: number): boolean {
  const c = String(item?.caption ?? "");
  return c.includes(`#${backNo}`) && (/in front of/i.test(c) || /behind/i.test(c) || /occludes/i.test(c));
}

const OCCLUSION_SENTENCE_RE = /[,;.]?\s*(?:In front of|Behind)\s[^,.;]*#{0,1}[^,.;]*/gi;

/** 写前后关系：往 front.caption 追加/替换遮挡句（谁在前、挡住 back 的哪一部分），同时剥掉旧句。 */
export function applyOcclusion(doc: LayoutDoc, front: number, back: number): LayoutDoc {
  const items = [...doc.items];
  const f = { ...items[front] };
  const b = items[back];
  const fr = f.rect;
  const br = b.rect;
  // front 中心相对 back 中心的偏移 → 挡住 back 的哪一部分
  const dx = (fr.x + fr.w / 2) - (br.x + br.w / 2);
  const dy = (fr.y + fr.h / 2) - (br.y + br.h / 2);
  const dir =
    Math.abs(dx) > Math.abs(dy) ? (dx > 0 ? "right" : "left")
      : dy > 0 ? "lower" : "upper";
  const kind = b.label === "text" ? "text block" : b.label === "character" ? "character" : "object";
  const sentence = `In front of the ${kind} #${back + 1}, occluding its ${dir} part`;
  // 剥掉旧的前后句（两种方向都剥），只留最新一句
  const base = String(f.caption ?? "").replace(OCCLUSION_SENTENCE_RE, "").trim().replace(/[;,]$/, "");
  f.caption = base ? `${base}; ${sentence}` : sentence;
  items[front] = f;
  return { ...doc, items };
}

export interface LayoutCheck {
  errors: string[];
  warnings: string[];
}

/** 导出闸（与 skill 自查同口径）：错误必须修，提醒不拦。 */
export function checkLayout(doc: LayoutDoc): LayoutCheck {
  const errors: string[] = [];
  const warnings: string[] = [];
  const jm = msg().editors.jsonNode.check;
  const w = Number(doc.width) || 0;
  const h = Number(doc.height) || 0;
  if (!(w > 0) || !(h > 0)) errors.push(jm.canvasMissing);
  else {
    if (w % 16 !== 0 || h % 16 !== 0) errors.push(jm.canvasMultiple);
    const items = doc.items;
    items.forEach((it, i) => {
      const name = it.id || `#${i + 1}`;
      if (!String(it.caption ?? "").trim()) errors.push(fmt(jm.captionEmpty, { name }));
      if (it.label === "text" && !String(it.text ?? "").length) errors.push(fmt(jm.textWithoutText, { name }));
      const r = it.rect;
      if (!isLayoutRect(r) || r.w <= 0 || r.h <= 0) errors.push(fmt(jm.bboxNotFour, { name }));
      else if (r.x < 0 || r.y < 0 || r.x + r.w > w || r.y + r.h > h) errors.push(fmt(jm.bboxOutOfCanvas, { name }));
      else if (it.label === "text" && r.h < 24) warnings.push(fmt(jm.textTooFlat, { name }));
    });
    const hasBg = items.some((it) => {
      const r = it.rect;
      return isLayoutRect(r) && r.x <= 0 && r.y <= 0 && r.x + r.w >= w && r.y + r.h >= h;
    });
    if (!hasBg) warnings.push(jm.noBackground);
    if (items.length > 24) warnings.push(jm.tooManyItems);
    // 分镜纪律（分格格 = 格类型或 object+形状）：格间沟 ≥24px（贴死的格会糊成一张图）、并排格顶边对齐（不齐则人物跨格）
    const panelBoxes = items
      .map((it, idx) => ({ idx, isPanel: isPanelItem(it), r: it.rect }))
      .filter((p) => p.isPanel && isLayoutRect(p.r));
    for (let i = 0; i < panelBoxes.length; i++) {
      for (let j = i + 1; j < panelBoxes.length; j++) {
        const a = panelBoxes[i].r;
        const b = panelBoxes[j].r;
        const yOverlap = Math.min(a.y + a.h, b.y + b.h) - Math.max(a.y, b.y);
        if (yOverlap < 0.5 * Math.min(a.h, b.h)) continue; // 不同行带
        const xGap = Math.max(a.x, b.x) - Math.min(a.x + a.w, b.x + b.w);
        if (xGap > 0 && xGap < 24)
          warnings.push(fmt(jm.panelGap, { a: panelBoxes[i].idx + 1, b: panelBoxes[j].idx + 1, gap: Math.round(xGap) }));
        const xOverlap = Math.min(a.x + a.w, b.x + b.w) - Math.max(a.x, b.x);
        if (xOverlap <= 0 && Math.abs(a.y - b.y) > 2)
          warnings.push(fmt(jm.panelTopMismatch, { a: panelBoxes[i].idx + 1, b: panelBoxes[j].idx + 1, diff: Math.round(Math.abs(a.y - b.y)) }));
      }
    }
  }
  if (!String(doc.summary?.caption ?? "").trim()) errors.push(jm.summaryCaptionEmpty);
  return { errors, warnings };
}
