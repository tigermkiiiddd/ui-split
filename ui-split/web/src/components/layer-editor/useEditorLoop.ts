import { useCallback, useEffect, useRef, useState } from "react";
import { clientLog } from "../../api";
import { clampCameraZoom, LAYER_EDITOR } from "../../config/settings";
import { fmt, msg } from "../../i18n/messages";
import { loadPixelCanvas } from "../../image/pixelSource";
import type { CropHandle, CropRect } from "../../image/crop";
import type { LayoutDoc } from "../../image/mossJson";
import {
  EDITABLE_ISSUE_TEXT,
  editableIssueOf,
  editableLayer,
  layerById,
  maskRefusal,
  newLayerId,
  overlayViewFlags,
  updateLayer,
  viewPatchOf,
  type EditorLayer,
  type LayerDoc,
  type ViewPatch,
} from "../../image/layerDoc";
import { createHistory } from "../../image/layerHistory";
import { MissingLayerImageError } from "../../image/layerCompose";
import { retainPixelBuffers } from "./pixelReuse";
import { DEFRINGE_BAND_PX, defringeBand, defringeBandGrid, featherRingAlpha } from "../../image/defringe";
import type { ResampleMode } from "../../image/resample";
import type { Guide } from "../../image/guides";
import {
  boxContains,
  bufferRectToCanvasRect,
  canvasRectToBufferRect,
  clampRect,
  clearRegion,
  copyRegion,
  normalizeDragRect,
  readRegion,
  rectEmpty,
  stampBuffer,
  unionRect,
  writeRegion,
  type Rect,
} from "../../image/layerPixels";
import {
  maskAt,
  maskBoundsOf,
  selectionContains,
  type EditorSelection,
  type SelectionMask,
} from "../../image/selection";

/**
 * 图层编辑器的状态机：视图 + 文档 + 像素缓冲 + 选区/浮动块 + 历史。
 *
 * 三条不变量（改这个文件前先读）：
 *
 * 1. **像素真相在缓冲里**（`buffers` 是 layerId → canvas）。`EditorLayer.url` 只是上次存档的快照。
 *    截图、导出、缩略图一律读缓冲——读 url 会静默拿到编辑前的旧像素。
 * 2. **选区与浮动块活在画布坐标**，落到某一层的缓冲前必须经 `canvasRectToBufferRect` 换算
 *    （图层被缩放过时两者不等，混用会改错地方）。
 * 3. **撤销栈只有一份**，像素条目与文档条目共栈，才能保证"撤销一步"与"上一步操作"始终对齐。
 *    像素条目存脏矩形的 before/after 快照；文档条目存整份文档快照（文档不含像素，很便宜）。
 */

/* ===== 视图数学（纯函数，沿用 pixelView.ts 的同一口径） ===== */

export interface EditorView {
  cx: number;
  cy: number;
  zoom: number;
}

export interface StageSize {
  w: number;
  h: number;
}

export function docToScreen(view: EditorView, stage: StageSize, x: number, y: number) {
  return { x: (x - view.cx) * view.zoom + stage.w / 2, y: (y - view.cy) * view.zoom + stage.h / 2 };
}

export function screenToDoc(view: EditorView, stage: StageSize, sx: number, sy: number) {
  return { x: (sx - stage.w / 2) / view.zoom + view.cx, y: (sy - stage.h / 2) / view.zoom + view.cy };
}

export function fitView(canvas: { w: number; h: number }, stage: StageSize): EditorView {
  if (stage.w <= 0 || stage.h <= 0) return { cx: canvas.w / 2, cy: canvas.h / 2, zoom: 1 };
  const pad = LAYER_EDITOR.stagePaddingPx;
  const availW = Math.max(16, stage.w - pad * 2);
  const availH = Math.max(16, stage.h - pad * 2);
  const zoom = clampCameraZoom(Math.min(availW / Math.max(1, canvas.w), availH / Math.max(1, canvas.h)));
  return { cx: canvas.w / 2, cy: canvas.h / 2, zoom };
}

export function zoomViewAt(view: EditorView, stage: StageSize, sx: number, sy: number, nextZoom: number): EditorView {
  const zoom = clampCameraZoom(nextZoom);
  const anchor = screenToDoc(view, stage, sx, sy);
  const after = screenToDoc({ ...view, zoom }, stage, sx, sy);
  return { cx: view.cx + (anchor.x - after.x), cy: view.cy + (anchor.y - after.y), zoom };
}

/** 以视图中心为锚缩放（键盘缩放用：没有指针位置可选）。 */
export function zoomViewCentered(view: EditorView, stage: StageSize, nextZoom: number): EditorView {
  return zoomViewAt(view, stage, stage.w / 2, stage.h / 2, nextZoom);
}

/**
 * 让**指定画布区域**铺满舞台（放大镜拖框用）。
 *
 * 与"适合窗口"（整张画布）只是区域不同，共用同一套换算：缩放取横纵能同时装下的倍率，中心对准区域中心。
 */
export function viewForRegion(region: Rect, stage: StageSize): EditorView {
  const w = Math.max(1, region.w);
  const h = Math.max(1, region.h);
  if (stage.w <= 0 || stage.h <= 0) return { cx: region.x + w / 2, cy: region.y + h / 2, zoom: 1 };
  return {
    cx: region.x + w / 2,
    cy: region.y + h / 2,
    zoom: clampCameraZoom(Math.min(stage.w / w, stage.h / h)),
  };
}

/** 量舞台尺寸（随窗口/侧栏变化重算）。 */
export function useStageSize(ref: React.RefObject<HTMLElement | null>): StageSize {
  const [size, setSize] = useState<StageSize>({ w: 0, h: 0 });
  useEffect(() => {
    const el = ref.current;
    if (!el) return;
    const measure = () => {
      const r = el.getBoundingClientRect();
      setSize({ w: Math.round(r.width), h: Math.round(r.height) });
    };
    measure();
    const ro = new ResizeObserver(measure);
    ro.observe(el);
    return () => ro.disconnect();
  }, [ref]);
  return size;
}

/* ===== 浮动块：被"抠起来"的一块像素 ===== */

/**
 * 浮动块 = 用户正拖着/缩放着的一块**从选区抠出来的**像素。它不属于任何一层的缓冲，
 * 直到落定才画回缓冲。
 *
 * 为什么需要它：移动像素不能原地做（拖的时候每帧都改缓冲，撤销与还原都无从下手），
 * 所以提起时先把这块像素抠出来、源区域清空或保留、拖动只改落点矩形，落定才一次性画回缓冲
 * 并生成**一步**撤销——拖多远都只是一个撤销步骤。
 *
 * 只从选区抠起，没有别的来源：粘贴走"新建图层"（见 addLayerFromCanvas），不经过浮动块。
 */
export interface FloatState {
  layerId: string;
  /** 抠出来的像素（原始分辨率；落定时按落点矩形缩放） */
  canvas: HTMLCanvasElement;
  /** 当前落点（画布坐标） */
  dest: Rect;
  /** 提起的源（该层缓冲坐标）+ 提起前的像素（取消时还原）+ 源是否已清空（移动=清、复制=留） */
  source: {
    bufRect: Rect;
    before: ImageData;
    cleared: boolean;
  };
}


/* ===== 历史条目 ===== */

export type UndoEntry =
  | {
      kind: "pixels";
      layerId: string;
      /** 作用目标：base = 位图缓冲（缺省），mask = 图层蒙版缓冲。 */
      target?: "base" | "mask";
      rect: Rect;
      before: ImageData;
      after: ImageData;
    }
  | { kind: "doc"; before: LayerDoc; after: LayerDoc }
  | { kind: "state"; before: StateSnapshot; after: StateSnapshot }
  /**
   * 框编辑（MOSS 版面框 / 拆 UI 元素框）：不进草稿后端，撤销重做经 `write` 回写到各自的唯一落库入口。
   * before/after 由产生方给出；`write` 即该框的落库路径（MOSS 的防抖保存 / moveBox）。
   */
  | { kind: "moss"; label: string; before: LayoutDoc; after: LayoutDoc; write: (doc: LayoutDoc) => void }
  | { kind: "splitBox"; label: string; before: CropRect; after: CropRect; write: (rect: CropRect) => void }
  /**
   * 草稿步的占位：挂了草稿 sink 时，草稿步本体在后端，这里只记「此处有一步草稿」，保证与框编辑按提交顺序交错撤销。
   */
  | { kind: "draft"; label: string };

/** 历史条目的菜单 / 草稿步标签（单一出处：草稿后端步标签与菜单标签同源）。 */
export function historyLabelOf(entry: UndoEntry): string {
  if (entry.kind === "moss" || entry.kind === "splitBox") return entry.label;
  if (entry.kind === "draft") return entry.label;
  const s = msg().layerEditor.draftStep;
  if (entry.kind === "pixels") return entry.target === "mask" ? s.mask : s.pixels;
  if (entry.kind === "state") return s.structure;
  return s.document;
}

/**
 * 结构性快照：文档 + 像素缓冲表 + 蒙版缓冲表 (+ 参考线) 一起进一条撤销记录。
 *
 * 凡是会改变"哪层有什么像素/蒙版"的操作（画布/图像大小、AI 移除、合并、蒙版增删、新建图层……）
 * 都必须走这一种条目。只存文档不够：文档不含像素，缓冲换了撤销回文档，像素对不上。
 * 缓冲按引用快照：写入像素的操作不改写旧 canvas（替换即换新 canvas），撤销即换回旧引用。
 * 参考线可选：不改参考线的操作不带它，撤销时不去动用户后来调过的参考线。
 */
export interface StateSnapshot {
  doc: LayerDoc;
  buffers: ReadonlyMap<string, HTMLCanvasElement>;
  masks: ReadonlyMap<string, HTMLCanvasElement>;
  guides?: Guide[];
}

/** 文档条目按层数估个字节量（文档不含像素，几十层也就几十 KB）。 */
function docBytes(doc: LayerDoc): number {
  return 400 + doc.layers.length * 512;
}

/** 结构性快照的字节估值：文档 + 参考线 + 去重后的全部缓冲像素。 */
function stateEntryBytes(before: StateSnapshot, after: StateSnapshot): number {
  let bytes = docBytes(before.doc) + docBytes(after.doc) + ((before.guides?.length ?? 0) + (after.guides?.length ?? 0)) * 64;
  const seen = new Set<HTMLCanvasElement>();
  for (const snap of [before, after]) {
    for (const store of [snap.buffers, snap.masks]) {
      for (const c of store.values()) {
        if (seen.has(c)) continue;
        seen.add(c);
        bytes += c.width * c.height * 4;
      }
    }
  }
  return bytes;
}

/** 撤销条目的字节估值（两处历史构造共用，避免口径分叉）。 */
function entryBytes(e: UndoEntry): number {
  if (e.kind === "draft") return 0;
  if (e.kind === "moss" || e.kind === "splitBox") return 1024; // 框文档 / 矩形，几 KB 以内
  if (e.kind === "doc") return docBytes(e.before) + docBytes(e.after);
  if (e.kind === "state") return stateEntryBytes(e.before, e.after);
  return e.before.data.byteLength + e.after.data.byteLength;
}

/** 缓冲画布 → PNG 字节（保存时把位图/蒙版落成资产用）。 */
export async function canvasToPngBytes(c: HTMLCanvasElement): Promise<ArrayBuffer> {
  const blob = await new Promise<Blob | null>((resolve) => c.toBlob(resolve, "image/png"));
  if (!blob) throw new Error(msg().layerEditor.loop.encodePngFailed);
  return blob.arrayBuffer();
}

/** 把快照的缓冲表原地换成快照内容（原地：编辑器拿的是同一个 Map 引用）。 */
function replaceStoreContents(
  store: Map<string, HTMLCanvasElement>,
  snap: ReadonlyMap<string, HTMLCanvasElement>
): void {
  store.clear();
  for (const [id, c] of snap) store.set(id, c);
}

/**
 * 草稿后端接管撤销栈的接收端（`useLayerDraftLifecycle` 挂载）。
 * 挂上后：每次提交经 `record` 交给 sink（编辑器本地撤销栈不再入栈）；撤销/重做整个转给 `undo`/`redo`，
 * 由 sink 调后端草稿操作栈，再以返回的文档 `replaceDoc` 回编辑器。
 */
export interface DraftHistorySink {
  /** 返回 false = 这一步没进草稿（未就绪 / 无草稿），调用方不得在本地栈留占位。 */
  record: (entry: UndoEntry) => boolean;
  undo: () => void;
  redo: () => void;
  /** 无损操作（显隐 / 锁定 / 蒙版开关）：不进操作栈，但要落草稿（刷新与其它页签可见）。 */
  view: (patch: ViewPatch) => void;
}

export interface EditorLoop {
  doc: LayerDoc;
  /** 文档最新值（同一事件里 setState 可能还没刷新，手势收尾等同步逻辑用它） */
  docNow: () => LayerDoc;
  /** 像素缓冲表（只读视图：写入一律走 commitStructural / 像素动作，禁止旁路写） */
  buffers: ReadonlyMap<string, HTMLCanvasElement>;
  /** 图层蒙版缓冲表（只读视图；layerId → canvas，与位图缓冲同尺寸同坐标系；白（不透明 alpha）=显露） */
  masks: ReadonlyMap<string, HTMLCanvasElement>;
  /** 正在编辑蒙版的层 id；null = 正常编辑位图。绘画落墨由此切到蒙版缓冲。 */
  maskEditId: string | null;
  setMaskEditId: (id: string | null) => void;
  /** 给层挂蒙版（全白 = 全显露），并进入蒙版编辑态 */
  /** 挂蒙版；拒绝时返回原因（不改任何状态），成功返回 null */
  addMask: (layerId: string) => string | null;
  /** 删除层的蒙版（连同缓冲），退出蒙版编辑态 */
  removeMask: (layerId: string) => void;
  /** 载入失败的层（画布上画红框提示，保存时被拦） */
  failedLayers: ReadonlySet<string>;
  /** 失败原因（layerId → 可读文案） */
  loadErrors: ReadonlyMap<string, string>;
  /** 重试失败层 */
  retryFailedLayers: () => void;
  /** 像素改动计数器：缓冲是原地改的，靠它触发重绘 */
  pixelVersion: number;
  view: EditorView;
  setView: React.Dispatch<React.SetStateAction<EditorView>>;
  /** 当前选区：矩形（框选/全选）或掩码（魔棒，含半透明软边）。 */
  selection: EditorSelection | null;
  float: FloatState | null;
  /** 浮动块最新值（liftSelection 之后同一事件里 state 还没刷新，拖动起点要读它的真实落点） */
  floatNow: () => FloatState | null;
  /** 框选橡皮筋预览（纯视图态） */
  marquee: Rect | null;
  setMarquee: (r: Rect | null) => void;
  canUndo: boolean;
  canRedo: boolean;

  /* --- 文档动作（都进历史） --- */
  commitDoc: (mutate: (d: LayerDoc) => LayerDoc) => void;
  /**
   * 无损视图标记（显隐 / 锁定 / 蒙版开关）：立即生效、**不进撤销栈**，挂了草稿则落草稿。
   * mutate 只允许改视图标记（结构改动一律走 commitDoc / commitStructural，否则会丢历史）。
   */
  commitView: (mutate: (d: LayerDoc) => LayerDoc) => void;
  /** 图层拖动/缩放的起止（整段一个撤销步骤） */
  beginDocGesture: () => void;
  endDocGesture: () => void;
  /** 放弃文档手势：还原到 beginDocGesture 时的文档，不进历史（Esc 取消拖动用） */
  cancelDocGesture: () => void;
  /** 拖动过程中的实时写入（不进历史） */
  applyDoc: (mutate: (d: LayerDoc) => LayerDoc) => void;
  /**
   * 结构性改动（凡是改变文档、像素缓冲或蒙版缓冲的非像素动作）的**唯一**写入口：
   * 一条撤销记录同时还原文档、像素缓冲、蒙版与（若给出）参考线。
   * - buffers/masks 缺省 = 沿用当前表；给出 = 整表替换（调用方基于 loop.buffers/masks 构造新表）。
   * - guidesBefore/guidesAfter 都给出才会参与撤销/重做；不改参考线的操作整个省略。
   * 调用前由调用方收掉浮动块、清选区（它们是画布坐标，结构改动后会错位）。
   */
  commitStructural: (args: {
    doc: LayerDoc;
    buffers?: ReadonlyMap<string, HTMLCanvasElement>;
    masks?: ReadonlyMap<string, HTMLCanvasElement>;
    guidesBefore?: Guide[];
    guidesAfter?: Guide[];
  }) => void;

  /* --- 像素动作 --- */
  bufferOf: (layerId: string) => HTMLCanvasElement | undefined;
  /** 正在被编辑的层（可见、未锁定、已选中）；无则 null */
  activeLayer: () => EditorLayer | null;
  setSelection: (r: Rect | null) => void;
  /** 魔棒产物：掩码选区（画布坐标）；null = 清除。 */
  setSelectionMask: (m: SelectionMask | null) => void;
  selectAll: () => void;
  /** 提起选区像素成浮动块；copy = 保留源（Alt 拖） */
  liftSelection: (copy: boolean) => string | null;
  /** 以一块像素新建图层（粘贴 / 取图） */
  addLayerFromCanvas: (content: HTMLCanvasElement, dest: Rect, name: string) => void;
  setFloatDest: (dest: Rect) => void;
  /** 落定浮动块：按所选重采样模式烘进像素（缩放的那一刻才定死插值）。 */
  commitFloat: (mode: ResampleMode) => void;
  cancelFloat: () => void;
  deleteSelection: (opts?: { feather?: boolean; defringe?: boolean }) => string | null;
  /** 翻转选中层整幅缓冲（镜像，非旋转）：h = 左右、v = 上下；错误为可读文案 */
  flipLayer: (axis: "h" | "v") => string | null;
  /** 整文档替换（草稿恢复专用）：清缓冲/历史/选区/浮动块后按新文档重新装载，不标脏；
   *  `restoredMasks` 是草稿恢复出的蒙版缓冲（可选），清空后注入。 */
  replaceDoc: (next: LayerDoc, restoredMasks?: ReadonlyMap<string, HTMLCanvasElement>) => void;
  /**
   * 把**每层缓冲落成资产**并回写文档里的 url / maskUrl（保存时调用一次）。
   *
   * 为什么要做：文档随节点状态持久化，但像素真相在缓冲里。只存文档里的旧 url =
   * 重开看到的是编辑前的内容；不存蒙版 = 蒙版直接丢失（曾经就是这样塌陷的）。
   * 交出的是"可持久化的文档"：每层 url/maskUrl 指向刚登记好的资产，edited 清零。
   * `register` 由调用方注入（资产登记是 api 层的事，这个 hook 不直连后端）。
   */
  persistBuffers: (register: (bytes: ArrayBuffer) => Promise<string>) => Promise<LayerDoc>;
  /** 复制选区像素：**源缓冲的原始分辨率**（一个像素都不重采样）；选择区不在该层上时 null。 */
  /** 铅笔/魔棒等像素动作的统一前置检查：活动层 + 缓冲；错误为可读文案 */
  pixelTarget: () => { layer: EditorLayer; buf: HTMLCanvasElement; target?: "base" | "mask" } | string;
  /** 铅笔收笔：一笔 = 一条像素撤销记录（target 缺省 = 位图缓冲） */
  commitPixelEdit: (layerId: string, rect: Rect, before: ImageData, after: ImageData, target?: "base" | "mask") => void;
  /** 即时重绘（铅笔逐段落墨后调，笔画期间没有文档变更可依赖） */
  repaint: () => void;
  /** 复制选区像素：成功交出画布；失败交出可读原因（蒙版编辑中 / 选区不在层上 等）。 */
  copySelection: () => HTMLCanvasElement | string;
  undo: () => void;
  redo: () => void;
  /** 挂/摘草稿历史接收端（null = 本地撤销栈）。挂上即清空本地栈；草稿深度由 sink 经 setDraftDepth 回填。 */
  attachDraftHistory: (sink: DraftHistorySink | null) => void;
  /** 草稿后端的撤销/重做深度（只在挂了 sink 时参与 canUndo/canRedo）。 */
  setDraftDepth: (depth: { undo: number; redo: number }) => void;
  /** 框编辑等外部提交入栈（唯一入栈口；挂了草稿时按顺序与草稿步交错）。 */
  recordEntry: (entry: UndoEntry) => void;
  /** 下一步撤销 / 重做的菜单标签（无则 undefined）。 */
  undoLabel: string | undefined;
  redoLabel: string | undefined;
}

/**
 * 图层媒体引用规范化解析：
 * 接收可能是已登记直链（/api/gen?id=...）、外链/blob/data、本机绝对路径、res://、
 * 或者裸 variantId。统一解析为浏览器可直接 fetch 的完整合法 URL，绝不让 variantId 裸奔报 404。
 */
export function resolveLayerUrl(url: string | undefined | null): string {
  if (!url) return "";
  const raw = url.trim();
  if (raw.startsWith("draft://")) {
    return "";
  }
  // 后端接口地址一律原样使用（/api/gen、草稿像素块 /api/layer-draft/blob…）：
  // 它们已是可直接 fetch 的完整地址，绝不能再被下面的「变体引用」规则误认、套进 /api/gen?id=（曾导致撤销后底图 400）。
  if (/^(blob:|data:|https?:|\/api\/)/i.test(raw)) {
    return raw;
  }
  // 识别变体引用：含至少两段斜杠，或者段内包含 /v0. /task_ /ref_ /img_
  const unslashed = raw.startsWith("/") ? raw.slice(1) : raw;
  const parts = unslashed.split("/");
  const isVariant =
    (parts.length >= 3 && !parts[0].includes(":") && !raw.startsWith("\\\\")) ||
    unslashed.includes("/ref_") ||
    unslashed.includes("/task_") ||
    /\/v\d+(\.[a-zA-Z0-9]+)?$/i.test(unslashed);

  if (isVariant) {
    return `/api/gen?id=${encodeURIComponent(unslashed)}`;
  }

  // 本地绝对路径走 /api/media
  if (/^[a-zA-Z]:[\\/]/.test(raw) || raw.startsWith("\\\\") || (raw.startsWith("/") && !raw.startsWith("res:"))) {
    return `/api/media?path=${encodeURIComponent(raw)}`;
  }

  // res:// 工程贴图路径走 /api/texture
  if (raw.startsWith("res://")) {
    return `/api/texture?path=${encodeURIComponent(raw)}`;
  }

  return `/api/gen?id=${encodeURIComponent(raw)}`;
}

/** 撤销快照预算（对齐标注器 useLayerCanvas 的同口径）。 */
const UNDO_MAX_STEPS = 50;
const UNDO_MAX_BYTES = 256 * 1024 * 1024;

/**
 * 像素动作的落点解析（单源）：蒙版编辑态（且就是该层）落到**蒙版缓冲**，否则落位图缓冲。
 * `pixelTarget`（笔/填充等）与 `selectionTarget`（选区动作）共用，两边路由不许分叉。
 * 曲线层没有像素，由调用方在此之前拒绝。返回字符串 = 不可落笔的原因（可读文案）。
 */
export function resolvePixelBuffer(
  layer: EditorLayer,
  maskEditId: string | null,
  buffers: ReadonlyMap<string, HTMLCanvasElement>,
  masks: ReadonlyMap<string, HTMLCanvasElement>
): { buf: HTMLCanvasElement; target: "base" | "mask" } | string {
  if (maskEditId && maskEditId === layer.id) {
    const mb = masks.get(layer.id);
    if (!mb) return msg().layerEditor.loop.maskNotReady;
    return { buf: mb, target: "mask" };
  }
  const buf = buffers.get(layer.id);
  if (!buf) return msg().layerEditor.loop.pixelsLoading;
  return { buf, target: "base" };
}

export function useEditorLoop(
  initial: LayerDoc,
  onGuidesRestore?: (guides: Guide[]) => void
): EditorLoop {
  const [doc, setDocState] = useState<LayerDoc>(initial);
  const docRef = useRef<LayerDoc>(initial);
  /** 撤销/重做画布级条目时把参考线交还编辑器（参考线状态在编辑器里，不在本 hook）。 */
  const guidesRestoreRef = useRef(onGuidesRestore);
  guidesRestoreRef.current = onGuidesRestore;
  const [view, setView] = useState<EditorView>(() => ({
    cx: initial.canvas.w / 2,
    cy: initial.canvas.h / 2,
    zoom: 1,
  }));

  // 像素缓冲（layerId → canvas）：原地改，靠 pixelVersion 触发重绘
  const buffersRef = useRef<Map<string, HTMLCanvasElement>>(new Map());
  /** 图层蒙版缓冲（layerId → canvas）：与位图缓冲同尺寸同坐标系；存在性以 doc.hasMask 为准。 */
  const masksRef = useRef<Map<string, HTMLCanvasElement>>(new Map());
  /** 正在编辑蒙版的层 id（null = 正常编辑位图） */
  const [maskEditId, setMaskEditId] = useState<string | null>(null);
  const [pixelVersion, setPixelVersion] = useState(0);
  const repaint = useCallback(() => setPixelVersion((v) => v + 1), []);

  const [selection, setSelectionState] = useState<EditorSelection | null>(null);
  const [floatState, setFloatState] = useState<FloatState | null>(null);
  const floatRef = useRef<FloatState | null>(null);
  const [marquee, setMarquee] = useState<Rect | null>(null);

  const historyRef = useRef(
    createHistory<UndoEntry>({
      maxSteps: UNDO_MAX_STEPS,
      maxBytes: UNDO_MAX_BYTES,
      sizeOf: entryBytes,
    })
  );
  const [depth, setDepth] = useState({ undo: 0, redo: 0 });
  /**
   * 草稿后端接管历史（见 `DraftHistorySink`）：挂上后每次提交走 sink，本地撤销栈不再入栈，
   * 撤销/重做交给后端草稿操作栈；深度由 sink 经 `setDraftDepth` 回填。
   */
  const draftSinkRef = useRef<DraftHistorySink | null>(null);
  /**
   * 挂了 sink 时的统一顺序：本地栈是唯一的交错权威——草稿步在本地只留 `draft` 占位，框编辑留真条目；
   * 撤销/重做按本地栈顶分派（占位 → sink，框条目 → 回写）。本地栈空时兜底给 sink（挂载前就存在的草稿步）。
   */
  const draftDepthRef = useRef({ undo: 0, redo: 0 });
  /** 框编辑把本地重做栈清了、但草稿后端的重做步仍在：此时兜底重做会误放旧步，置位后禁止兜底重做，直到草稿再记一步。 */
  const staleRedoRef = useRef(false);
  const computeDepth = useCallback((): { undo: number; redo: number } => {
    const local = historyRef.current.depth();
    if (!draftSinkRef.current) return local;
    const d = draftDepthRef.current;
    return { undo: local.undo + d.undo, redo: local.redo + (staleRedoRef.current ? 0 : d.redo) };
  }, []);
  const syncDepth = useCallback(() => setDepth(computeDepth()), [computeDepth]);
  /** 唯一的提交记录入口：所有入栈点都经它（框编辑与草稿步在挂了 sink 时按上面的规则交错）。 */
  const recordEntry = useCallback(
    (entry: UndoEntry) => {
      const sink = draftSinkRef.current;
      if (!sink) {
        historyRef.current.push(entry);
      } else if (entry.kind === "moss" || entry.kind === "splitBox") {
        historyRef.current.push(entry);
        if (draftDepthRef.current.redo > 0) staleRedoRef.current = true;
      } else if (sink.record(entry)) {
        staleRedoRef.current = false;
        historyRef.current.push({ kind: "draft", label: historyLabelOf(entry) });
      }
      syncDepth();
    },
    [syncDepth]
  );
  const attachDraftHistory = useCallback(
    (sink: DraftHistorySink | null) => {
      draftSinkRef.current = sink;
      historyRef.current.reset();
      draftDepthRef.current = { undo: 0, redo: 0 };
      staleRedoRef.current = false;
      syncDepth();
    },
    [syncDepth]
  );
  const setDraftDepth = useCallback(
    (next: { undo: number; redo: number }) => {
      draftDepthRef.current = next;
      syncDepth();
    },
    [syncDepth]
  );

  // 撤销字节预算按画幅动态调：4K 图一次整层操作（before+after）≈128MB，固定 256MB 只够撤两步。
  // 基线 256MB，画幅超过 1M 像素后按 像素×256B 上浮（上限 1GB，防手滑改超大画布吃光内存）。
  useEffect(() => {
    const px = Math.max(1, initial.canvas.w) * Math.max(1, initial.canvas.h);
    const budget = px <= 1_000_000 ? UNDO_MAX_BYTES : Math.min(1024 * 1024 * 1024, px * 256);
    historyRef.current.setMaxBytes(budget);
  }, [initial.canvas.w, initial.canvas.h]);

  const gestureBeforeRef = useRef<LayerDoc | null>(null);

  const writeDoc = useCallback((next: LayerDoc) => {
    docRef.current = next;
    setDocState(next);
  }, []);

  const setFloat = useCallback((next: FloatState | null) => {
    floatRef.current = next;
    setFloatState(next);
  }, []);

  /* ===== 缓冲装载：文档里每层缺缓冲就载入（走通用载入器，失败可读可重试） ===== */

  /**
   * 装载走 `loadPixelCanvas`（`image/pixelSource.ts` 的通用像素源载入器；宫格切分/滤镜/图层合成同源）：
   * fetch → 检查 HTTP 状态与字节数 → 解码，**失败抛出可读原因**。
   *
   * 为什么不能用显示图的 `loadImage`：它失败时静默返回 null——表现为"画布空白、界面无提示、
   * 连请求记录都没有"，实测让我查了半天；而且显示图可能是缩略档（带 w=），拿它当像素源会静默降分辨率。
   *
   * 也不要用"正在载入"标记防重复：曾这么写，配上 StrictMode 双调用变成永久死锁
   * （第一次标记并起请求、第二次因此跳过、第一次回调又被自己的 cancelled 丢掉 → 谁都没载入）。
   * 现在谁跑谁载，已有缓冲由 `buffersRef.has` 保证不被覆盖。
   */
  const [failedLayers, setFailedLayers] = useState<ReadonlySet<string>>(() => new Set());
  /** 失败原因（layerId → 可读文案）：画布红框与面板提示都用它 */
  const [loadErrors, setLoadErrors] = useState<ReadonlyMap<string, string>>(() => new Map());
  /** 重试计数：自增即让装载 effect 重跑一遍 */
  const [reloadTick, setReloadTick] = useState(0);
  const failedRef = useRef<Map<string, string>>(new Map());

  const noteFailure = useCallback((layerId: string, reason: string) => {
    failedRef.current.set(layerId, reason);
    setFailedLayers(new Set(failedRef.current.keys()));
    setLoadErrors(new Map(failedRef.current));
  }, []);

  useEffect(() => {
    let alive = true;
    for (const layer of doc.layers) {
      // 蒙版：持久化过的层（maskUrl 有值）重开时按它重建蒙版缓冲。
      // 缺这条 = 蒙版只在保存前的会话里活着，重开就没了（蒙版塌陷的根因）。
      if (layer.hasMask && layer.maskUrl && !masksRef.current.has(layer.id)) {
        const maskUrl = layer.maskUrl;
        const resolvedMaskUrl = resolveLayerUrl(maskUrl);
        void loadPixelCanvas(resolvedMaskUrl)
          .then((buf) => {
            if (!alive) return;
            if (docRef.current.layers.find((l) => l.id === layer.id)?.maskUrl !== maskUrl) return;
            if (masksRef.current.has(layer.id)) return;
            masksRef.current.set(layer.id, buf);
            repaint();
          })
          .catch((err: unknown) => {
            if (!alive) return;
            noteFailure(layer.id, fmt(msg().layerEditor.shared.maskLoadFailed, { detail: String((err as { message?: unknown })?.message ?? err) }));
          });
      }
      // 新粘贴/取图进来的层还没有 url（缓冲已就位）：没有可拉取的东西，跳过；智能图层优先拉 sourceUrl
      const rawTarget = (layer.kind === "smart" && layer.sourceUrl) ? layer.sourceUrl : layer.url;
      if (!rawTarget || rawTarget.startsWith("draft://")) continue;
      if (buffersRef.current.has(layer.id)) continue;
      const resolvedTarget = resolveLayerUrl(rawTarget);
      if (!resolvedTarget) continue;
      void loadPixelCanvas(resolvedTarget)
        .then((buf) => {
          if (!alive) return;
          const cur = docRef.current.layers.find((l) => l.id === layer.id);
          if (!cur) return;
          // 另一路先载完 → 丢弃这份，别覆盖（两层同 URL 也必须各持一份缓冲）
          if (buffersRef.current.has(layer.id)) return;
          // 仅当当前层已有新缓冲，且当前层 url 发生了变更时才丢弃；
          // 如果当前层还没有缓冲，绝不能把好不容易拿到手里的真实像素丢掉！
          if (cur.url !== layer.url && buffersRef.current.has(layer.id)) return;

          buffersRef.current.set(layer.id, buf);
          if (failedRef.current.delete(layer.id)) {
            setFailedLayers(new Set(failedRef.current.keys()));
            setLoadErrors(new Map(failedRef.current));
          }
          repaint();
          // 缓冲尺寸是像素真相；文档里的 srcW/srcH 只作载入前的估值，不符则以缓冲为准
          if (layer.srcW !== buf.width || layer.srcH !== buf.height) {
            writeDoc({
              ...docRef.current,
              layers: docRef.current.layers.map((l) =>
                l.id === layer.id ? { ...l, srcW: buf.width, srcH: buf.height } : l
              ),
            });
          }
        })
        .catch((err: unknown) => {
          if (!alive) return;
          noteFailure(layer.id, String((err as { message?: unknown })?.message ?? err));
        });
    }
    return () => {
      alive = false;
    };
  }, [doc.layers, repaint, writeDoc, noteFailure, reloadTick]);

  /** 重试失败层（面板「重试」按钮）：清掉失败记录，并将损坏的 draft 占位还原为原始资产 URL，再让装载 effect 重跑。 */
  const retryFailedLayers = useCallback(() => {
    failedRef.current.clear();
    setFailedLayers(new Set());
    setLoadErrors(new Map());
    const origLayers = initial.layers;
    let healed = false;
    const nextLayers = docRef.current.layers.map((l) => {
      if (!l.url || l.url.startsWith("draft://")) {
        const orig = origLayers.find((o) => o.id === l.id);
        if (orig?.url && !orig.url.startsWith("draft://")) {
          healed = true;
          return { ...l, url: orig.url };
        }
      }
      return l;
    });
    if (healed) {
      writeDoc({ ...docRef.current, layers: nextLayers });
    }
    setReloadTick((n) => n + 1);
  }, [initial.layers, writeDoc]);

  /* ===== 查询 ===== */

  const bufferOf = useCallback((layerId: string) => buffersRef.current.get(layerId), []);

  const activeLayer = useCallback((): EditorLayer | null => {
    return editableLayer(docRef.current) ?? null;
  }, []);

  /** 当前活动层 + 其缓冲（像素动作的统一前置检查；选区形状由各动作自行处理矩形/掩码）。
   *  蒙版编辑态下返回的是**蒙版缓冲**（绘画落墨自然落到蒙版上）；曲线层没有像素，明确拒绝。 */
  const pixelTarget = useCallback(
    (): { layer: EditorLayer; buf: HTMLCanvasElement; target?: "base" | "mask" } | string => {
      const layer = activeLayer();
      if (!layer) return EDITABLE_ISSUE_TEXT[editableIssueOf(docRef.current) ?? "no-selection"];
      if ((layer.kind ?? "pixel") === "curve") return msg().layerEditor.loop.curveNoPixelsDraw;
      const routed = resolvePixelBuffer(layer, maskEditId, buffersRef.current, masksRef.current);
      if (typeof routed === "string") return routed;
      return { layer, buf: routed.buf, target: routed.target };
    },
    [activeLayer, maskEditId]
  );

  /** 需要"有一块选区"的像素动作的统一前置检查（矩形或掩码都行）。落点路由与 `pixelTarget` 同源：
   *  蒙版编辑态下选区动作作用于**蒙版缓冲**（选区删除 = 遮蔽，不是删像素）。 */
  const selectionTarget = useCallback(
    (): { layer: EditorLayer; buf: HTMLCanvasElement; sel: EditorSelection; target: "base" | "mask" } | string => {
      const layer = activeLayer();
      if (!layer) return EDITABLE_ISSUE_TEXT[editableIssueOf(docRef.current) ?? "no-selection"];
      if ((layer.kind ?? "pixel") === "curve") return msg().layerEditor.loop.curveNoPixelsSelect;
      const routed = resolvePixelBuffer(layer, maskEditId, buffersRef.current, masksRef.current);
      if (typeof routed === "string") return routed;
      const sel = selection;
      if (!sel) return msg().layerEditor.loop.pickRectFirst;
      return { layer, buf: routed.buf, sel, target: routed.target };
    },
    [activeLayer, selection, maskEditId]
  );

  const markEdited = useCallback(
    (layerId: string) => {
      writeDoc(updateLayer(docRef.current, layerId, { edited: true }));
    },
    [writeDoc]
  );

  /* ===== 图层蒙版 ===== */



  /* ===== 文档动作 ===== */

  const commitDoc = useCallback(
    (mutate: (d: LayerDoc) => LayerDoc) => {
      const before = docRef.current;
      const after = mutate(before);
      if (after === before) return;
      writeDoc(after);
      recordEntry({ kind: "doc", before, after });
      syncDepth();
    },
    [writeDoc, syncDepth, recordEntry]
  );

  /**
   * 无损视图标记：只写文档，不进撤销栈。挂了草稿则把差异交给 sink 落库（后端不记步，只 bump revision）。
   * 没挂草稿时仅本地生效，与「本地撤销栈」口径一致。
   */
  const commitView = useCallback(
    (mutate: (d: LayerDoc) => LayerDoc) => {
      const before = docRef.current;
      const after = mutate(before);
      if (after === before) return;
      writeDoc(after);
      const patch = viewPatchOf(before, after);
      if (Object.keys(patch).length > 0) draftSinkRef.current?.view(patch);
    },
    [writeDoc]
  );

  /**
   * 把一份结构性快照整体落回编辑器（文档 + 缓冲表 + 蒙版表 + 参考线（若快照带了））。
   * 撤销/重做/提交共用。缓冲表原地替换（编辑器拿的是同一个 Map 引用，读方不必重取）。
   */
  const applyStateSnapshot = useCallback(
    (snap: StateSnapshot) => {
      writeDoc(keepSelectedLayer(snap.doc, docRef.current.selectedId));
      replaceStoreContents(buffersRef.current, snap.buffers);
      replaceStoreContents(masksRef.current, snap.masks);
      if (snap.guides !== undefined) guidesRestoreRef.current?.(snap.guides);
      repaint();
    },
    [writeDoc, repaint]
  );

  const commitStructural = useCallback(
    (args: {
      doc: LayerDoc;
      buffers?: ReadonlyMap<string, HTMLCanvasElement>;
      masks?: ReadonlyMap<string, HTMLCanvasElement>;
      guidesBefore?: Guide[];
      guidesAfter?: Guide[];
    }) => {
      // 先快照"改前"（缓冲按引用复制一份表，表里的 canvas 本身不动）
      const before: StateSnapshot = {
        doc: docRef.current,
        buffers: new Map(buffersRef.current),
        masks: new Map(masksRef.current),
        guides: args.guidesBefore,
      };
      const after: StateSnapshot = {
        doc: args.doc,
        buffers: new Map(args.buffers ?? buffersRef.current),
        masks: new Map(args.masks ?? masksRef.current),
        guides: args.guidesAfter,
      };
      applyStateSnapshot(after);
      recordEntry({ kind: "state", before, after });
      syncDepth();
    },
    [applyStateSnapshot, syncDepth, recordEntry]
  );

  /** 给层挂蒙版：建一块全白（alpha 255 = 全显露）的蒙版缓冲，标 hasMask，进入蒙版编辑态。
   *  同时选中该层——蒙版编辑是"落墨目标"状态，落墨走 `pixelTarget`（按选中层解析），
   *  选不中就是"蒙版在编辑、笔却打在别的层上"的错位（实测踩到）。
   *  挂蒙版是结构改动，进撤销栈（Ctrl+Z 能撤掉"挂蒙版"本身）。 */
  const addMask = useCallback(
    (layerId: string): string | null => {
      const layer = layerById(docRef.current, layerId);
      if (!layer) return msg().layerEditor.shared.canvasLayerNotFound;
      if (layer.hasMask) {
        writeDoc({ ...docRef.current, selectedId: layerId });
        setMaskEditId(layerId);
        return null;
      }
      const refusal = maskRefusal(layer);
      if (refusal) return refusal;
      const buf = buffersRef.current.get(layerId);
      const w = buf?.width ?? Math.max(1, Math.round(layer.w));
      const h = buf?.height ?? Math.max(1, Math.round(layer.h));
      const mask = document.createElement("canvas");
      mask.width = w;
      mask.height = h;
      const mctx = mask.getContext("2d");
      if (!mctx) return msg().layerEditor.shared.canvas2dUnavailable;
      mctx.fillStyle = "#ffffff";
      mctx.fillRect(0, 0, w, h);
      const nextMasks = new Map(masksRef.current);
      nextMasks.set(layerId, mask);
      commitStructural({
        doc: { ...updateLayer(docRef.current, layerId, { hasMask: true }), selectedId: layerId },
        masks: nextMasks,
      });
      setMaskEditId(layerId);
      return null;
    },
    [commitStructural, writeDoc]
  );

  /** 删除蒙版：结构改动，进撤销栈（误删可 Ctrl+Z 找回，蒙版像素原样在快照里）。 */
  const removeMask = useCallback(
    (layerId: string) => {
      const nextMasks = new Map(masksRef.current);
      nextMasks.delete(layerId);
      setMaskEditId((cur) => (cur === layerId ? null : cur));
      commitStructural({
        doc: updateLayer(docRef.current, layerId, { hasMask: false }),
        masks: nextMasks,
      });
    },
    [commitStructural]
  );

  const beginDocGesture = useCallback(() => {
    gestureBeforeRef.current = docRef.current;
  }, []);

  const endDocGesture = useCallback(() => {
    const before = gestureBeforeRef.current;
    gestureBeforeRef.current = null;
    if (!before) return;
    const after = docRef.current;
    if (after === before) return;
    recordEntry({ kind: "doc", before, after });
    syncDepth();
  }, [syncDepth, recordEntry]);

  /** 放弃文档手势：文档还原到 beginDocGesture 时的样子，不进历史。没有进行中的文档手势 = 什么都不做。 */
  const cancelDocGesture = useCallback(() => {
    const before = gestureBeforeRef.current;
    gestureBeforeRef.current = null;
    if (!before) return;
    writeDoc(before);
  }, [writeDoc]);

  const applyDoc = useCallback(
    (mutate: (d: LayerDoc) => LayerDoc) => {
      writeDoc(mutate(docRef.current));
    },
    [writeDoc]
  );

  /* ===== 选区 ===== */

  const setSelection = useCallback((r: Rect | null) => {
    setSelectionState(r && !rectEmpty(r) ? { kind: "rect", rect: r } : null);
  }, []);

  /** 魔棒产物：掩码选区（画布坐标）；null = 清除。 */
  const setSelectionMask = useCallback((m: SelectionMask | null) => {
    setSelectionState(m ? { kind: "mask", mask: m } : null);
  }, []);

  const selectAll = useCallback(() => {
    const c = docRef.current.canvas;
    setSelectionState({ kind: "rect", rect: { x: 0, y: 0, w: Math.max(1, c.w), h: Math.max(1, c.h) } });
  }, []);

  /**
   * 掩码 → 缓冲像素的选中率（0..1）。缓冲像素反查画布坐标再查掩码——
   * 与取色/魔棒同一套比例换算，图层被缩放过时依然对位。
   */
  const maskRateAtBuffer = useCallback(
    (mask: SelectionMask, layer: EditorLayer, buf: { w: number; h: number }, bx: number, by: number): number => {
      const cx = layer.x + bx * (layer.w / buf.w);
      const cy = layer.y + by * (layer.h / buf.h);
      return maskAt(mask, cx, cy) / 255;
    },
    []
  );

  /* ===== 浮动块 ===== */

  /**
   * 抠起选区像素成浮动块。矩形选区走原有矩形路径；**掩码选区按选中率逐像素参与**：
   * 抠出 = alpha × 选中率（半透明软边带过去），擦除 = alpha × (1 - 选中率)。
   * 撤销快照 = 选区外接矩形的**操作前**整块（rebuild 走浮动的既有机制，不受形状影响）。
   */
  const liftSelection = useCallback(
    (copy: boolean): string | null => {
      const target = selectionTarget();
      if (typeof target === "string") return target;
      // 浮动块是"图层位图里的一块像素"，蒙版没有可浮动的像素语义——明确拒绝，不静默动位图
      if (target.target === "mask") return msg().layerEditor.loop.maskLiftBlocked;
      const { layer, buf, sel } = target;
      if (floatRef.current) return msg().layerEditor.loop.floatPending;
      const bufSize = { w: buf.width, h: buf.height };

      if (sel.kind === "rect") {
        const rect = canvasRectToBufferRect(layer, bufSize, sel.rect);
        if (!rect) return msg().layerEditor.shared.selectionNotOnLayer;
        const before = readRegion(buf, rect);
        const lifted = copyRegion(buf, rect);
        if (!copy) clearRegion(buf, rect);
        markEdited(layer.id);
        repaint();
        setFloat({
          layerId: layer.id,
          canvas: lifted,
          // 落点初值 = 选区本身（浮起来时原地不动）
          dest: bufferRectToCanvasRect(layer, bufSize, rect),
          source: { bufRect: rect, before, cleared: !copy },
        });
        return null;
      }

      const bounds = maskBoundsOf(sel.mask);
      if (!bounds) return msg().layerEditor.shared.selectionEmpty;
      const rect = canvasRectToBufferRect(layer, bufSize, bounds);
      if (!rect) return msg().layerEditor.shared.selectionNotOnLayer;
      const before = readRegion(buf, rect);
      const lifted = document.createElement("canvas");
      lifted.width = rect.w;
      lifted.height = rect.h;
      const lctx = lifted.getContext("2d");
      if (!lctx) return msg().layerEditor.loop.canvas2dLower;
      const liftedImg = lctx.createImageData(rect.w, rect.h);
      const erased = new ImageData(new Uint8ClampedArray(before.data), rect.w, rect.h);
      for (let by = 0; by < rect.h; by += 1) {
        for (let bx = 0; bx < rect.w; bx += 1) {
          const rate = maskRateAtBuffer(sel.mask, layer, bufSize, rect.x + bx, rect.y + by);
          if (rate <= 0) continue;
          const i = (by * rect.w + bx) * 4;
          liftedImg.data[i] = before.data[i];
          liftedImg.data[i + 1] = before.data[i + 1];
          liftedImg.data[i + 2] = before.data[i + 2];
          liftedImg.data[i + 3] = before.data[i + 3] * rate;
          if (!copy) erased.data[i + 3] = before.data[i + 3] * (1 - rate);
        }
      }
      lctx.putImageData(liftedImg, 0, 0);
      if (!copy) writeRegion(buf, rect, erased);
      markEdited(layer.id);
      repaint();
      setFloat({
        layerId: layer.id,
        canvas: lifted,
        dest: bufferRectToCanvasRect(layer, bufSize, rect),
        source: { bufRect: rect, before, cleared: !copy },
      });
      return null;
    },
    [markEdited, repaint, selectionTarget, setFloat, maskRateAtBuffer]
  );

  /**
   * 以一块像素新建一个图层（粘贴 / 取图的落点）。
   *
   * 为什么粘贴不走浮动块：浮动块是"当前图层里的一块像素"，落定即融进那一层、之后分不开；
   * 而粘贴进来的内容按 PS 习惯应该**自成一图层**——能单独移动/缩放/调透明度/删除，
   * 不满意直接删那层，不必撤销。
   *
   * 缓冲先于文档注册：装载 effect 见到这个新层时缓冲已就位，不会去拉一个还不存在的 url。
   */
  const addLayerFromCanvas = useCallback(
    (content: HTMLCanvasElement, dest: Rect, name: string): void => {
      const before = docRef.current;
      const id = newLayerId(before.layers);
      /**
       * **不把目标矩形裁进画布**：图层允许出画布（出界部分导出时自然被裁），这是本编辑器的
       * 既有口径；这里若裁一刀，裁的还只是宽或高（`clampRect` 只切单边）→ 宽高比被改坏，
       * 用户看到的是"粘贴进来的内容被压扁"（实测踩到）。位置与尺寸原样落，超出部分交给画布裁。
       */
      const rect: Rect = {
        x: Math.round(dest.x),
        y: Math.round(dest.y),
        w: Math.max(1, Math.round(dest.w)),
        h: Math.max(1, Math.round(dest.h)),
      };
      const layer: EditorLayer = {
        id,
        name,
        // 还没有资产：edited=true 让保存时把它登记成正式资产并回填 url
        url: "",
        srcW: content.width,
        srcH: content.height,
        x: rect.x,
        y: rect.y,
        w: rect.w,
        h: rect.h,
        opacity: 1,
        visible: true,
        edited: true,
      };
      // 新层放栈顶并选中：贴进来的内容立刻可以移动/缩放/删除
      const after: LayerDoc = { ...before, layers: [...before.layers, layer], selectedId: id };
      const nextBuffers = new Map(buffersRef.current);
      nextBuffers.set(id, content);
      commitStructural({ doc: after, buffers: nextBuffers });
    },
    [commitStructural]
  );

  const setFloatDest = useCallback((dest: Rect) => {
    const f = floatRef.current;
    if (!f) return;
    setFloat({ ...f, dest });
  }, [setFloat]);

  /**
   * 落定浮动块：一次性画回缓冲，并把"提起 + 移动/缩放 + 落定"合成**一步**撤销。
   *
   * 撤销快照的重建（这里是最绕的一处，所以写清楚）：
   * - 移动模式下源区域在提起时就被清空了，所以"提起前"的状态不能直接读；
   * - 但我们有源区域的 before 快照，先取源∪落点这块的当前像素，再把源快照写回它的位置，
   *   得到的就是这块区域在**操作前**的完整样子；
   * - 落定后再取一次即"操作后"。两步快照 = 一步撤销。
   */
  const commitFloat = useCallback((mode: ResampleMode) => {
    const f = floatRef.current;
    if (!f) return;
    const layer = layerById(docRef.current, f.layerId);
    const buf = buffersRef.current.get(f.layerId);
    if (!layer || !buf) {
      setFloat(null);
      return;
    }
    const bufSize = { w: buf.width, h: buf.height };
    const destBuf = canvasRectToBufferRect(layer, bufSize, f.dest);
    if (!destBuf) {
      // 落点完全不在层上：把源像素还回去（移动模式）后结束
      if (f.source.cleared) {
        writeRegion(buf, f.source.bufRect, f.source.before);
        repaint();
      }
      setFloat(null);
      return;
    }

    const union = clampRect(unionRect(f.source.bufRect, destBuf), bufSize)!;
    const beforeU = readRegion(buf, union);
    if (f.source.cleared) {
      // 把源像素写回快照的对应位置，重建"操作前"
      const src = f.source.before;
      const offX = f.source.bufRect.x - union.x;
      const offY = f.source.bufRect.y - union.y;
      for (let y = 0; y < src.height; y += 1) {
        for (let x = 0; x < src.width; x += 1) {
          const si = (y * src.width + x) * 4;
          const di = ((y + offY) * union.w + (x + offX)) * 4;
          beforeU.data[di] = src.data[si];
          beforeU.data[di + 1] = src.data[si + 1];
          beforeU.data[di + 2] = src.data[si + 2];
          beforeU.data[di + 3] = src.data[si + 3];
        }
      }
    }
    stampBuffer(buf, f.canvas, destBuf, { w: f.canvas.width, h: f.canvas.height }, mode);
    const afterU = readRegion(buf, union);
    recordEntry({ kind: "pixels", layerId: f.layerId, rect: union, before: beforeU, after: afterU });
    syncDepth();

    markEdited(f.layerId);
    repaint();
    // 落定后的选区跟到**实际写入的范围**（浮动框与层的交集），不是浮动框本身：
    // 浮动框超出层时那部分内容没写进去，选区不该包括它（否则下次操作会指向不存在的像素）。
    const written = bufferRectToCanvasRect(layer, bufSize, destBuf);
    const nextSel = clampRect(written, { w: docRef.current.canvas.w, h: docRef.current.canvas.h });
    setSelectionState(nextSel ? { kind: "rect", rect: nextSel } : null);
    setFloat(null);
  }, [markEdited, repaint, setFloat, syncDepth]);

  const cancelFloat = useCallback(() => {
    const f = floatRef.current;
    if (!f) return;
    const buf = buffersRef.current.get(f.layerId);
    if (buf && f.source.cleared) {
      writeRegion(buf, f.source.bufRect, f.source.before);
      repaint();
    }
    setFloat(null);
  }, [repaint, setFloat]);

  /* ===== 选区像素动作 ===== */

  const deleteSelection = useCallback((opts?: { feather?: boolean; defringe?: boolean }): string | null => {
    const target = selectionTarget();
    if (typeof target === "string") return target;
    const { layer, buf, sel, target: dest } = target;
    if (floatRef.current) cancelFloat();
    const bufSize = { w: buf.width, h: buf.height };

    if (sel.kind === "rect") {
      const rect = canvasRectToBufferRect(layer, bufSize, sel.rect);
      if (!rect) return msg().layerEditor.shared.selectionNotOnLayer;
      const before = readRegion(buf, rect);
      clearRegion(buf, rect);
      const after = readRegion(buf, rect);
      // 落点是蒙版时条目带 target=mask：撤销/脏标记都按蒙版走（清零 alpha = 遮蔽）
      recordEntry({ kind: "pixels", layerId: layer.id, target: dest, rect, before, after });
      syncDepth();
      markEdited(layer.id);
      repaint();
      return null;
    }

    // 掩码选区（**一个选区、两套逻辑**，用户定稿）：核心 = 原版魔棒口径 alpha × (1 - 选中率)
    // 实删；选区外再强行扩一圈单独处理。圈上两个**互相独立**的开关：软边（压 alpha）与
    // 换色（洗 RGB），不捆在一起。
    // 蒙版落点：圈上的换色/软边是对**位图颜色**的解混（背景色从被删像素现算），蒙版缓冲的 RGB 只是占位白，
    // 没有"背景色"语义——两个开关在蒙版上不生效，只保留核心 alpha 删除（选中率 × alpha → 遮蔽）。
    const edge: { feather?: boolean; defringe?: boolean } = dest === "mask" ? {} : (opts ?? {});
    const bounds = maskBoundsOf(sel.mask);
    if (!bounds) return null;
    // 任一开关开 = 外扩圈也进快照/写回范围：改动只发生在圈上，撤销记录必须覆盖它，
    // 否则 Ctrl+Z 会留下"删掉了但边缘回不去"的半状态。
    const pad = edge.feather || edge.defringe ? DEFRINGE_BAND_PX : 0;
    const baseRect = canvasRectToBufferRect(layer, bufSize, bounds);
    const rect = baseRect
      ? {
          x: Math.max(0, baseRect.x - pad),
          y: Math.max(0, baseRect.y - pad),
          w: Math.min(bufSize.w, baseRect.x + baseRect.w + pad) - Math.max(0, baseRect.x - pad),
          h: Math.min(bufSize.h, baseRect.y + baseRect.h + pad) - Math.max(0, baseRect.y - pad),
        }
      : null;
    if (!rect) return null;
    const before = readRegion(buf, rect);
    const after = new ImageData(new Uint8ClampedArray(before.data), rect.w, rect.h);
    // 背景本色 = 完全选中的被删像素（删除前颜色）的众数色（32 级量化桶取均值）：
    // 掩码本身不带种子色，外扩圈解混要用的背景色从被删内容里现算。
    const bgBuckets = new Map<number, { n: number; r: number; g: number; b: number }>();
    for (let by = 0; by < rect.h; by += 1) {
      for (let bx = 0; bx < rect.w; bx += 1) {
        const rate = maskRateAtBuffer(sel.mask, layer, bufSize, rect.x + bx, rect.y + by);
        if (rate <= 0) continue;
        const i = (by * rect.w + bx) * 4;
        after.data[i + 3] = before.data[i + 3] * (1 - rate);
        if (rate > 0.99) {
          const key = ((before.data[i] >> 3) << 10) | ((before.data[i + 1] >> 3) << 5) | (before.data[i + 2] >> 3);
          const bk = bgBuckets.get(key) ?? { n: 0, r: 0, g: 0, b: 0 };
          bk.n += 1;
          bk.r += before.data[i];
          bk.g += before.data[i + 1];
          bk.b += before.data[i + 2];
          bgBuckets.set(key, bk);
        }
      }
    }
    let bgMode: { r: number; g: number; b: number } | null = null;
    let bgBest = 0;
    for (const bk of bgBuckets.values()) {
      if (bk.n > bgBest) {
        bgBest = bk.n;
        bgMode = { r: Math.round(bk.r / bk.n), g: Math.round(bk.g / bk.n), b: Math.round(bk.b / bk.n) };
      }
    }
    // 外扩圈特殊处理（只碰选区外贴边那一圈，核心与更外面不动）。两个独立开关：
    // ① 换色（defringe）：圈的 RGB 洗成 8 方向最近不透明主体色（抠图管线 Defringe 同款，
    //    alpha 一概不动）；
    // ② 软边（feather）：按"掺了多少背景色"压圈的 alpha（featherRingAlpha 解混：alpha ×
    //    前景占比，越贴背景越透明，纯前景不动）。背景色取不到（没有完全选中的像素）就跳过。
    if (edge.feather || edge.defringe) {
      const whole = readRegion(buf, { x: 0, y: 0, w: bufSize.w, h: bufSize.h });
      // 把删除结果**逐行**叠进整幅视图：after 是 rect.w 宽的行主序块，rect 不横跨整幅时
      // 线性 set 会把第 2 行起全部错位（行进给 = bufSize.w ≠ rect.w）。搜索"最近不透明
      // 主体"必须看到删除后的 alpha（被删像素 α=0 才不会被当成主体色）。
      for (let row = 0; row < rect.h; row += 1) {
        const srcStart = row * rect.w * 4;
        whole.data.set(
          after.data.subarray(srcStart, srcStart + rect.w * 4),
          ((rect.y + row) * bufSize.w + rect.x) * 4
        );
      }
      const selGrid = new Uint8Array(rect.w * rect.h);
      for (let by = 0; by < rect.h; by += 1) {
        for (let bx = 0; bx < rect.w; bx += 1) {
          if (maskRateAtBuffer(sel.mask, layer, bufSize, rect.x + bx, rect.y + by) > 0) {
            selGrid[by * rect.w + bx] = 1;
          }
        }
      }
      const ring = defringeBandGrid(selGrid, rect);
      if (edge.defringe) defringeBand(whole.data, bufSize.w, bufSize.h, ring, rect);
      if (edge.feather && bgMode) featherRingAlpha(whole.data, bufSize.w, bufSize.h, ring, rect, bgMode);
      // 逐行拷回（同上，行进给对齐）
      for (let row = 0; row < rect.h; row += 1) {
        const dstStart = row * rect.w * 4;
        after.data.set(
          whole.data.subarray(((rect.y + row) * bufSize.w + rect.x) * 4, ((rect.y + row) * bufSize.w + rect.x) * 4 + rect.w * 4),
          dstStart
        );
      }
    }
    writeRegion(buf, rect, after);
    recordEntry({ kind: "pixels", layerId: layer.id, target: dest, rect, before, after });
    syncDepth();
    markEdited(layer.id);
    repaint();
    return null;
  }, [cancelFloat, markEdited, repaint, selectionTarget, syncDepth, maskRateAtBuffer]);

  /**
   * 翻转选中层的整幅缓冲（**镜像，不是旋转**）：h = 左右、v = 上下。
   * 选区不裁范围（翻转的是整层，PS Image>Flip 口径）；整幅入像素撤销（一条记录）。
   */
  const flipLayer = useCallback(
    (axis: "h" | "v"): string | null => {
      const layer = activeLayer();
      if (!layer) return msg().layerEditor.shared.noLayerSelected;
      if ((layer.kind ?? "pixel") === "curve") return msg().layerEditor.shared.curveNoPixels;
      const buf = buffersRef.current.get(layer.id);
      if (!buf) return msg().layerEditor.loop.pixelsLoadingFlip;
      const ctx = buf.getContext("2d", { willReadFrequently: true });
      if (!ctx) return msg().layerEditor.shared.canvas2dUnavailable;
      const w = buf.width;
      const h = buf.height;
      const before = ctx.getImageData(0, 0, w, h);
      const flipped = document.createElement("canvas");
      flipped.width = w;
      flipped.height = h;
      const fctx = flipped.getContext("2d");
      if (!fctx) return msg().layerEditor.shared.canvas2dUnavailable;
      fctx.translate(axis === "h" ? w : 0, axis === "v" ? h : 0);
      fctx.scale(axis === "h" ? -1 : 1, axis === "v" ? -1 : 1);
      fctx.drawImage(buf, 0, 0);
      ctx.clearRect(0, 0, w, h);
      ctx.drawImage(flipped, 0, 0);
      const after = ctx.getImageData(0, 0, w, h);
      recordEntry({ kind: "pixels", layerId: layer.id, rect: { x: 0, y: 0, w, h }, before, after });
      syncDepth();
      markEdited(layer.id);
      repaint();
      return null;
    },
    [activeLayer, markEdited, repaint, syncDepth]
  );

  /**
   * 整文档替换（草稿回源 / 撤销重做 / 外部 agent 采用结果）：重置历史/选区/浮动块/失败记录，按新文档装载。
   * 像素缓冲**按层复用**（见 `pixelReuse.ts`）：来源未变且无未落盘编辑的层沿用旧缓冲与蒙版，不清空重载，
   * 避免批量采用时整张画布反复清空、闪烁；只有新增或来源变了的层交给装载 effect 重新载入，
   * 新文档里已不存在的层缓冲随之释放。
   * 装载走既有管线（层 url 指向草稿的 objectURL 即可），不标脏——草稿本身就是"已存"状态。
   * `restoredMasks` 是草稿里恢复出来的蒙版缓冲（可选），优先于旧蒙版。
   */
  const replaceDoc = useCallback(
    (next: LayerDoc, restoredMasks?: ReadonlyMap<string, HTMLCanvasElement>) => {
      const kept = retainPixelBuffers({
        prev: docRef.current,
        next,
        buffers: buffersRef.current,
        masks: masksRef.current,
        restoredMasks,
      });
      // 原地改写（Map 对象身份不变，hook 返回的只读视图仍指向同一份）
      buffersRef.current.clear();
      for (const [id, c] of kept.buffers) buffersRef.current.set(id, c);
      masksRef.current.clear();
      for (const [id, c] of kept.masks) masksRef.current.set(id, c);
      setMaskEditId(null);
      failedRef.current.clear();
      setFailedLayers(new Set());
      setLoadErrors(new Map());
      // 挂了草稿 sink 时 replaceDoc 每次草稿回写都会进来，本地栈要保住（它是框编辑与草稿步的交错顺序）
      if (!draftSinkRef.current) historyRef.current.reset();
      syncDepth();
      setSelectionState(null);
      setFloat(null);
      setMarquee(null);
      writeDoc(next);
    },
    [setFloat, writeDoc, syncDepth]
  );

  /**
   * 每层缓冲 → 资产，回写文档 url / maskUrl。
   *
   * 三条口径：
   * 1. **每层都落**（不只 edited 层）：缓冲才是像素真相，url 只是"编辑前的旧内容"；
   *    只登记改动层会让未改层在下游重采样/裁剪后与显示不一致。
   * 2. **曲线层没有像素**，跳过（它的全部状态就是 curvePoints，已在文档里）。
   * 3. **蒙版跟着层走**：hasMask 且有蒙版缓冲才登记 maskUrl；hasMask 成立却没缓冲
   *    一律报错——宁可拦住也不产出"标着有蒙版、打开却没有"的文档。
   */
  const persistBuffers = useCallback(
    async (register: (bytes: ArrayBuffer) => Promise<string>): Promise<LayerDoc> => {
      const d = docRef.current;
      const layers: EditorLayer[] = [];
      for (const l of d.layers) {
        if ((l.kind ?? "pixel") === "curve") {
          layers.push(l);
          continue;
        }
        const buf = buffersRef.current.get(l.id);
        if (!buf) throw new MissingLayerImageError(l.name, msg().layerEditor.loop.notLoaded);
        const url = await register(await canvasToPngBytes(buf));
        let maskUrl = l.maskUrl;
        if (l.hasMask) {
          const mask = masksRef.current.get(l.id);
          if (!mask) throw new MissingLayerImageError(l.name, msg().layerEditor.loop.maskBufferMissing);
          maskUrl = await register(await canvasToPngBytes(mask));
        }
        layers.push({ ...l, url, maskUrl, edited: false });
      }
      return { ...d, layers };
    },
    []
  );

  /**
   * 复制选区像素：交出**源缓冲里的原始分辨率**（一个像素都不重采样）。
   *
   * 三条口径：
   * 1. **原像素**。复制是把像素原样拿走，不能顺手缩放——缩一次就重采样一次，丢的是真像素。
   *    所以取的是图层缓冲坐标系下的矩形，而不是"按选区显示尺寸重建一块"。
   * 2. **越界处没有像素**，就不硬塞：交出的是缓冲里实际存在的那块（可能与选区视觉尺寸不同）。
   *    这不再会造成压扁——粘贴端现在按**原像素 1:1** 落，不拿它去填任何容器（见 pastePlacement）。
   * 3. 选择区完全不在该层上 → 原因文案（复制失败，调用方原样进提示条）。
   * 4. 蒙版编辑中拒绝：复制交出的是位图像素，蒙版不是图像，不能拿来粘贴。
   */
  const copySelection = useCallback((): HTMLCanvasElement | string => {
    const target = selectionTarget();
    if (typeof target === "string") return target;
    if (target.target === "mask") return msg().layerEditor.loop.maskCopyBlocked;
    const { layer, buf, sel } = target;
    const bufSize = { w: buf.width, h: buf.height };

    if (sel.kind === "rect") {
      const inLayer = canvasRectToBufferRect(layer, bufSize, sel.rect);
      if (!inLayer) return msg().layerEditor.shared.selectionNotOnLayer;
      // 原分辨率抠出（copyRegion 是 1:1 搬运，无重采样）
      return copyRegion(buf, inLayer);
    }

    // 掩码选区：交出外接矩形大小的一块，像素按选中率带 alpha——半透明软边原样保留
    const bounds = maskBoundsOf(sel.mask);
    if (!bounds) return msg().layerEditor.shared.selectionEmpty;
    const rect = canvasRectToBufferRect(layer, bufSize, bounds);
    if (!rect) return msg().layerEditor.shared.selectionNotOnLayer;
    const before = readRegion(buf, rect);
    const out = document.createElement("canvas");
    out.width = rect.w;
    out.height = rect.h;
    const octx = out.getContext("2d");
    if (!octx) return msg().layerEditor.shared.canvas2dUnavailable;
    const img = octx.createImageData(rect.w, rect.h);
    for (let by = 0; by < rect.h; by += 1) {
      for (let bx = 0; bx < rect.w; bx += 1) {
        const rate = maskRateAtBuffer(sel.mask, layer, bufSize, rect.x + bx, rect.y + by);
        if (rate <= 0) continue;
        const i = (by * rect.w + bx) * 4;
        img.data[i] = before.data[i];
        img.data[i + 1] = before.data[i + 1];
        img.data[i + 2] = before.data[i + 2];
        img.data[i + 3] = before.data[i + 3] * rate;
      }
    }
    octx.putImageData(img, 0, 0);
    return out;
  }, [selectionTarget, maskRateAtBuffer]);

  /**
   * 铅笔收笔：一笔 = 一条像素撤销记录（PS 同口径）。前置检查走 `editablePixelTarget`，
   * before/after 快照由调用方（StrokeCapture）增量捕获。
   */
  const commitPixelEdit = useCallback(
    (layerId: string, rect: Rect, before: ImageData, after: ImageData, target?: "base" | "mask") => {
      recordEntry({ kind: "pixels", layerId, target, rect, before, after });
      syncDepth();
      markEdited(layerId);
      repaint();
    },
    [markEdited, repaint, syncDepth, recordEntry]
  );

  /* ===== 撤销 / 重做 ===== */

  /**
   * 把一条历史条目落到编辑器上：`side` = 撤销取 before，重做取 after。
   * 像素条目按层 id 去找缓冲；找不到说明历史与缓冲已经脱节（所有结构改动都应走 commitStructural，
   * 正常不会发生），这里不再静默跳过，而是记日志，便于定位是哪条路径绕过了入栈。
   */
  const applyEntry = useCallback(
    (entry: UndoEntry, side: "before" | "after") => {
      if (entry.kind === "draft") return; // 草稿步占位：本体在后端，由 sink 回放
      if (entry.kind === "moss") {
        entry.write(entry[side]);
        return;
      }
      if (entry.kind === "splitBox") {
        entry.write(entry[side]);
        return;
      }
      // 撤销/重做回拨结构；视图标记按步的规则合并：这一步自己改过的标记回拨到目标快照，没动过的取当前文档（与后端 OverlayViewFlags 同口径）
      if (entry.kind === "state") {
        const snap = entry[side];
        applyStateSnapshot({ ...snap, doc: overlayViewFlags(snap.doc, docRef.current, entry.before.doc, entry.after.doc) });
      } else if (entry.kind === "doc") {
        writeDoc(keepSelectedLayer(overlayViewFlags(entry[side], docRef.current, entry.before, entry.after), docRef.current.selectedId));
      } else {
        const store = entry.target === "mask" ? masksRef.current : buffersRef.current;
        const buf = store.get(entry.layerId);
        if (!buf) {
          // i18n-exempt: 发给 clientLog 的日志文本，仅开发者查看
          clientLog("image.layerEditor", "撤销/重做条目缺缓冲（历史与缓冲脱节）", {
            layerId: entry.layerId,
            target: entry.target ?? "base",
            side,
          });
          return;
        }
        writeRegion(buf, entry.rect, side === "before" ? entry.before : entry.after);
        repaint();
      }
    },
    [applyStateSnapshot, repaint, writeDoc]
  );

  const undo = useCallback(() => {
    // 浮动未落定时，历史里还没有"这次移动"的条目（条目在落定时才推入），
    // 所以撤销的语义就是取消这次浮动——源像素还原，与"撤销上一步操作"的直觉一致。
    if (floatRef.current) {
      cancelFloat();
      return;
    }
    // 草稿占位 → sink 撤销；本地栈空 → 兜底给 sink（挂载前的草稿步）；框条目 → 回写
    const entry = historyRef.current.undo();
    if (entry && entry.kind !== "draft") applyEntry(entry, "before");
    else draftSinkRef.current?.undo();
    syncDepth();
  }, [applyEntry, cancelFloat, syncDepth]);

  const redo = useCallback(() => {
    const entry = historyRef.current.redo();
    if (entry && entry.kind !== "draft") applyEntry(entry, "after");
    // 兜底重做（本地栈空）仅在草稿重做栈未被框编辑截断时允许
    else if (entry || !staleRedoRef.current) draftSinkRef.current?.redo();
    syncDepth();
  }, [applyEntry, syncDepth]);

  const docNow = useCallback(() => docRef.current, []);
  const floatNow = useCallback(() => floatRef.current, []);
  // 菜单标签读本地栈顶：每次入栈/出栈都经 syncDepth 触发重渲染，这里读到的即当前值
  const undoTop = historyRef.current.peekUndo();
  const redoTop = historyRef.current.peekRedo();

  return {
    doc,
    docNow,
    buffers: buffersRef.current,
    masks: masksRef.current,
    maskEditId,
    setMaskEditId,
    addMask,
    removeMask,
    failedLayers,
    loadErrors,
    retryFailedLayers,
    pixelVersion,
    view,
    setView,
    selection,
    float: floatState,
    floatNow,
    marquee,
    setMarquee,
    canUndo: depth.undo > 0,
    canRedo: depth.redo > 0,
    commitDoc,
    commitView,
    commitStructural,
    beginDocGesture,
    endDocGesture,
    cancelDocGesture,
    applyDoc,
    bufferOf,
    activeLayer,
    setSelection,
    setSelectionMask,
    selectAll,
    liftSelection,
    addLayerFromCanvas,
    setFloatDest,
    commitFloat,
    cancelFloat,
    deleteSelection,
    flipLayer,
    replaceDoc,
    persistBuffers,
    copySelection,
    pixelTarget,
    commitPixelEdit,
    /** 铅笔逐段落墨后的即时重绘（笔画期间没有文档变更可依赖）。 */
    repaint,
    undo,
    redo,
    attachDraftHistory,
    setDraftDepth,
    recordEntry,
    undoLabel: undoTop ? historyLabelOf(undoTop) : undefined,
    redoLabel: redoTop ? historyLabelOf(redoTop) : undefined,
  };
}

/**
 * 撤销/重做回放文档快照时**保住当前选中的图层**：选哪层是用户在图层面板定的工作状态，
 * 不是可撤销的编辑。快照里带着当时的 selectedId，原样写回 = 按一下 Ctrl+Z 当前图层就跳走，
 * 接下来的复制/粘贴/落笔全打在别的层上。当前选中层在目标快照里已不存在（如撤销掉的正是
 * 粘贴出来的那层）才退回快照自己的选中层。
 */
export function keepSelectedLayer(target: LayerDoc, selectedId: string | undefined): LayerDoc {
  if (!selectedId || target.selectedId === selectedId) return target;
  return layerById(target, selectedId) ? { ...target, selectedId } : target;
}

/**
 * 按下点该拖动哪一层——**PS 口径**：
 *
 * 1. **当前选中的层优先**：只要按点在它的范围内，就拖它。图层面板选了哪层，画布上拖的就是哪层，
 *    与"它上面还压着别的层"无关。（PS 就是这么用的：选层靠面板，画布上拖的是选中层。）
 * 2. 选中层不在按点下（或没选中）→ 找点中位置**最上面**的层，并顺势选中它
 *    （方便"看到哪层就拖哪层"，不用先去面板点一下）。
 *
 * 这个方法曾是"永远取最上面的层"，导致下层永远拖不到（用户实测指出不符合 PS 逻辑）。
 */
export function pickDragTarget(
  doc: LayerDoc,
  selectedId: string | undefined,
  x: number,
  y: number
): EditorLayer | undefined {
  const selected = layerById(doc, selectedId);
  if (selected && selected.visible && !selected.locked && boxContains(selected, x, y)) return selected;
  return hitLayerAt(doc, x, y);
}

/** 命中图层框（画布坐标）：从上往下找第一个可编辑层。曲线层没有像素，不参与命中。 */
export function hitLayerAt(doc: LayerDoc, x: number, y: number): EditorLayer | undefined {
  for (let i = doc.layers.length - 1; i >= 0; i -= 1) {
    const l = doc.layers[i];
    if (!l.visible || l.locked) continue;
    if ((l.kind ?? "pixel") === "curve") continue;
    if (boxContains(l, x, y)) return l;
  }
  return undefined;
}

/** 画布上的工具（只剩拆层工作流用得到的三组：移动 / 选区 / 文字）。 */
export type EditorTool = "select" | "ellipse" | "move" | "text";

/** 选区是否点在矩形内（拖动内容前判断）。 */
export function selectionHits(sel: EditorSelection | null, x: number, y: number): boolean {
  return selectionContains(sel, x, y);
}

/* ===== 按下时"该做什么"的路由表（纯函数） ===== */

/**
 * 指针按下的意图。**两个工具的分工在这里唯一表达**——
 * 之前它散在 onPointerDown 的 if 链里，于是被我改成了"有选区时两个工具一个样"，
 * 用户一眼看出"你没区分选择工具和移动工具"。抽成纯函数后可单测，改不回去。
 */
export type PointerIntent =
  /** 空格/中键：平移视图 */
  | { kind: "pan" }
  /** 浮动块手柄：缩放这块像素 */
  | { kind: "floatScale"; handle: CropHandle }
  /** 浮动块内部：搬这块像素 */
  | { kind: "floatMove" }
  /** 点在浮动块之外：落定它 */
  | { kind: "commitFloat" }
  /** 拖动整层位置 */
  | { kind: "layerMove"; layerId: string }
  /** 抠起选区像素搬走（copy = 保留源） */
  | { kind: "liftPixels"; copy: boolean }
  /** 挪动选区框本身（蚂蚁线动，像素不动） */
  | { kind: "moveSelection" }
  /** 拉出新选区（矩形 / 椭圆选框：拖一个外接框） */
  | { kind: "newSelection" }
  /** 什么都不做（如移动工具点在没有图层的位置） */
  | { kind: "none" };

export interface PointerRoute {
  tool: EditorTool;
  /** 有浮动块未落定 */
  hasFloat: boolean;
  /** 浮动块命中（null = 没命中它） */
  floatHit: CropHandle | null;
  /** 当前选区（null = 无；矩形或掩码） */
  selection: EditorSelection | null;
  /** 按下点是否落在选区内 */
  inSelection: boolean;
  /**
   * 按下点命中的"操作目标层"。**优先是当前选中的层**（PS 口径：拖动作用于选中层，
   * 只要点在它范围内），选中层不在点下才去找点中位置最上面的层。
   */
  hitLayerId: string | null;
  /** Alt：搬像素时保留原件 */
  alt: boolean;
  /** Shift：保留给选区组合（当前路由只读 alt，shift 由选区手势自己取） */
  shift: boolean;
  /**
   * 平铺模式锁（无缝贴图预览开着时为真）：选区/搬层/浮动块这些"两级坐标"动作
   * 与平铺预览的绕回语义冲突，一律禁。
   */
  tileLock?: boolean;
}

/**
 * 工具分工（纪律都在这里，别散进 if 链）：
 *
 * - **浮动块优先**：它还没落定，其它目标都不该抢它的手势；点在它外面 = 落定。
 * - **选框（M：矩形 / 椭圆）只管选区**：拖 = 拉新选区；在选区里面拖 = 挪选区框（蚂蚁线动、像素不动）。
 *   选框共用一套修饰键：Shift = 加选、Alt = 减选、Shift+Alt = 交叉（组合在选区手势里做）。
 * - **移动（V）只管位置**：有选区拖 = 搬那块像素；无选区拖 = 搬整层位置。
 * - **文字（T）不经过这里**：画布点击 = 新建文字图层，见 useEditorGestures 顶部。
 *
 * 内容缩放统一走浮动块手柄（抠起选区后拖手柄）——不再有独立的「缩放工具」。
 */
export function routePointerDown(route: PointerRoute): PointerIntent {
  // 1) 浮动块优先（它的手柄也在这一层判）
  if (route.hasFloat) {
    if (!route.floatHit) return { kind: "commitFloat" };
    return route.floatHit === "move"
      ? { kind: "floatMove" }
      : { kind: "floatScale", handle: route.floatHit };
  }

  // 2) 平铺模式锁：选区/搬层/浮动块操作全部拒绝。
  //    浮动块已存在时仍允许"点空白落定"——不能把落不下去的浮块留在画布上。
  if (route.tileLock) {
    if (route.tool === "select" || route.tool === "ellipse" || route.tool === "move") {
      return { kind: "none" };
    }
  }

  // 3) 选框工具（矩形 / 椭圆）：只管选区。在选区里面拖 = 挪选区框；
  //    按着 Shift / Alt 是要加选 / 减选，这时即使起点在选区里也是拉新框。
  if (route.tool === "select" || route.tool === "ellipse") {
    if (route.selection && route.inSelection && !route.shift && !route.alt) return { kind: "moveSelection" };
    return { kind: "newSelection" };
  }

  // 4) 移动工具：只管位置
  if (route.tool === "move") {
    if (route.selection) return { kind: "liftPixels", copy: route.alt };
    if (route.hitLayerId) return { kind: "layerMove", layerId: route.hitLayerId };
    return { kind: "none" };
  }

  // 5) 文字工具：画布点击落层由手势执行器直接处理（不产生拖动意图）
  return { kind: "none" };
}

/** 缩放档位按钮（settings 单源）。 */
export const ZOOM_STEPS = LAYER_EDITOR.zoomSteps;

export { normalizeDragRect };
