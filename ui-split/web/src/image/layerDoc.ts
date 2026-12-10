/**
 * 图层文档模型（简易 PS 式图片编辑器）——纯数据 + 纯函数，可单测。
 *
 * 三条口径，都是这台编辑器的地基（改动前先想清楚，别在 UI 里另立一套）：
 *
 * 1. **画布与图层是两种对象**。画布 = 输出范围（宽高 + 底色），图层 = 内容（引用一张图 +
 *    落在画布上的位置与缩放）。底图也只是普通一层，没有"背景层"这种特殊身份——
 *    和像素化那边「画布层 ≠ 裁剪，扩图是标准操作」同一口径。
 * 2. **图层位置允许在画布外**。画布外部分只是导出时被裁掉，不是非法数据（所以这里
 *    没有"钳进画布"函数）。把图层拖出边界再拖回来，位置不会丢。
 * 3. **变换是"矩形"**。一层的位置与大小 = 它在画布坐标系里的矩形（x/y/w/h，允许负坐标、
 *    允许与画布相交但不含）。旋转/斜切不做，所以不需要矩阵——矩形就是变换的完整表达。
 *
 * 图层引用的是**已登记资产的 URL**（/api/gen?id=… 或路径），不是像素数据本身：
 * 文档要能随画布存档往返（JSON），像素按需异步载入。
 */

import { identityCurvePoints, type CurvePoint } from "./curves";
import type { ResizeTrack } from "./resizeTrack";
import { msg } from "../i18n/messages";
import { fmt } from "../i18n/format";

/** 画布默认上限，防误拖出超大画布把导出撑爆。 */
export const MAX_CANVAS_SIDE = 8192;

/** 图层种类：像素层（有位图）| 曲线层（RGB 主曲线调整图层，作用于它下方已累积的画面，无位图）| 智能图层（独立原生高清分辨率，非破坏性）| 文字图层（后端渲染的位图 + 属性，位图即唯一渲染）。 */
export type LayerKind = "pixel" | "curve" | "smart" | "text";

/** 色段（渐变）：位置 0..1 + 颜色。 */
export interface GradientStop {
  offset: number;
  color: string;
}

/** 画笔（填充与描边共用）：纯色，或线性渐变（角度 + 至少两段色）。角度屏幕坐标：0=左→右，90=上→下。 */
export type PaintSpec =
  | { type: "solid"; color: string }
  | { type: "linear"; angle?: number; stops: GradientStop[] };

/** 描边：宽度 px（0 = 无）+ 画笔。 */
export interface StrokeSpec {
  width: number;
  fill?: PaintSpec;
}

/** 外发光：颜色、大小（模糊半径 px，0 = 关）、不透明度。 */
export interface GlowSpec {
  color: string;
  size: number;
  opacity?: number;
}

/** 投影：颜色、x/y 偏移 px、模糊半径 px（0 = 硬投影）、不透明度。 */
export interface ShadowSpec {
  color: string;
  offsetX: number;
  offsetY: number;
  blur: number;
  opacity?: number;
}

/** 文字控件属性（H 包）：位图由后端按这些属性渲染（/api/editor/text-render，唯一渲染处）。 */
export interface TextParams {
  content: string;
  /** 系统字体族名或用户上传字体名；空 = 默认字体。 */
  font?: string;
  fontSize?: number;
  /** 填充；缺省 = 纯白。 */
  fill?: PaintSpec;
  /** 描边；null/缺省 = 无。 */
  stroke?: StrokeSpec | null;
  /** 外发光；null/缺省 = 无。 */
  glow?: GlowSpec | null;
  /** 投影；null/缺省 = 无。 */
  shadow?: ShadowSpec | null;
  bold?: boolean;
  italic?: boolean;
  /** 字距（em）。 */
  letterSpacing?: number;
  /** 行距（倍数）。 */
  lineHeight?: number;
  /** 墨迹相对文字框的水平对齐（多行时也是行间对齐）；按笔画边缘，不按行框。 */
  hAlign?: "left" | "center" | "right";
  /** 墨迹相对文字框的垂直对齐；按笔画边缘。 */
  vAlign?: "top" | "middle" | "bottom";
  /**
   * 文字框（画布像素）：x/y 左上角；w/h 为 null = 按墨迹尺寸（框即字）。
   * 层位置由后端按框与对齐放置得出（渲染回写层 x/y）；拖动层时同步平移框（见 useEditorGestures）。
   */
  box?: TextBox | null;
  /**
   * 后端渲染回写的超框报告（只读派生，渲染请求不回传）：墨迹与框的尺寸、各方向超出像素（0 = 不超）。
   * 不自动缩放，属性栏据此提示。
   */
  fit?: TextFit | null;
  opacity?: number;
}

/** 文字框（画布像素）。w/h 为 null = 按墨迹尺寸。 */
export interface TextBox {
  x: number;
  y: number;
  w: number | null;
  h: number | null;
}

/** 超框报告（后端 TextRender.Place 产出）。 */
export interface TextFit {
  inkW: number;
  inkH: number;
  boxW: number;
  boxH: number;
  overLeft: number;
  overRight: number;
  overTop: number;
  overBottom: number;
}

/** 智能图层工作流/模型参数 */
export interface SmartParams {
  workflowId?: string;
  maxSampleEdge?: number;
  [key: string]: unknown;
}

/** 图层在画布坐标系里的矩形 + 透明度 + 可见性。 */
export interface EditorLayer {
  id: string;
  /** 层种类；缺省 = pixel（没有这个字段的旧文档一律按像素层对待）。 */
  kind?: LayerKind;
  /**
   * 曲线层的 RGB 主曲线控制点（0..1 单调点列，语义见 image/curves.ts）。
   * 曲线层**没有像素缓冲**——它的全部状态就是这组点，随文档快照进撤销栈（doc 型条目天然覆盖）。
   */
  curvePoints?: CurvePoint[];
  /** 文字图层属性（kind="text"）：位图由后端按它渲染（层 url 指向渲染结果），前端合成当位图层画。 */
  text?: TextParams;
  /**
   * 蒙版存在标记：真值 = 该层挂了图层蒙版。**编辑期间的像素真相在编辑器的 maskBuffers**
   * （layerId → canvas，白=显露黑=遮蔽经 alpha 口径），与位图缓冲同尺寸同坐标系。
   * 这个字段负责"有没有"：合成、草稿与**持久化**（maskUrl）据此决定带不带蒙版。
   */
  hasMask?: boolean;
  /**
   * 蒙版停用（开关关着）：真值 = 蒙版**暂时不参与显影**——画布显示、取色、保存合成都按没有蒙版处理，
   * 画面完整可见。蒙版数据原样保留（缓冲、maskUrl 都在），随时可再启用。缺省 = 启用。
   *
   * 这个开关只管「显影」这一个用途。蒙版同时是传给下游的条件数据（涂黑处 = 要改的地方），
   * 那条路只看 hasMask / maskUrl，不看这个开关——AI 改完之后要让人看到改动，所以把显影关掉，
   * 但同一张蒙版仍可继续当修改范围重跑。判定入口见 `maskApplies`。
   */
  maskDisabled?: boolean;
  /**
   * 蒙版位图引用（已登记资产 URL）——蒙版**保存后**的落点。
   *
   * 为什么必须单独存：蒙版像素不在 `url` 那张图里，只存位图 + hasMask 重开就只剩个空标记，
   * 蒙版内容等于丢失（曾经就是这样：蒙版只活在会话缓冲与草稿里，保存即塌陷）。
   * 与 `url` 同口径：这里只是**载入来源**，编辑期间真相在 maskBuffers。
   */
  maskUrl?: string;
  /**
   * 生成指导标记：该层参与 guidance 熔入（下游「烙入指导」把可见的 guidance 层叠到底图上）。
   * **只是数据标记，编辑器不解释它的用途**——编辑期间它就是个普通可见层，怎么消费是下游的事。
   */
  guidance?: boolean;
  /** 图层名（列表显示；取图自动给名，可改） */
  name: string;
  /**
   * 图层位图引用：打开编辑器时按它载入像素（已登记资产 URL；草稿恢复时是本地 objectURL）。
   *
   * 注意它的地位：**只是载入来源**。编辑期间像素真相在编辑器的缓冲里
   * （`layerPixels` 的 canvas），文档本身不参与"把改动存回去"——
   * 保存是把整张合成图登记成新资产；编辑中间态由草稿机制兜底
   * （`image/layerDraft.ts`，关闭自动存、重开自动恢复），不再是无草稿口径。
   */
  url: string;
  /**
   * 高清透明原图资产 URL（智能图层专属，如抠图 2K/2.5K 真实产物）。
   * 独立原生高清分辨率：画布缩放不改变原图的高清像素。
   */
  sourceUrl?: string;
  /** 智能图层参数（如工作流 ID、采样上限等）。 */
  smartParams?: SmartParams;
  /** 位图原始像素尺寸（导出按此与矩形换算缩放；载入后回填，0 = 未知） */
  srcW: number;
  srcH: number;
  /** 在画布坐标系里的矩形（允许出界；单位 = 画布像素） */
  x: number;
  y: number;
  w: number;
  h: number;
  /** 不透明度 0–1 */
  opacity: number;
  visible: boolean;
  /**
   * 锁定（用户定稿：「锁定图层不能删，不能移动，但是可以编辑」）：禁止删除、合并（作为上层被吃掉）、
   * 移动、缩放、斜切（位置与大小）；像素内容（画笔/橡皮/蒙版/选区删填/滤镜/翻转）照常可编辑。
   * 准入单源见 `lockedRefusal`（删/合并）与 `transformableLayer`（整层变换手柄）。
   */
  locked?: boolean;
  /**
   * 拆 UI 图层标记（后端写，前端只透传不解读）：split-original = 原图（最下面、锁定，不被拆 UI 改动）；
   * split-working-base = 工作底图（挖空/贴回都在它上面）。
   */
  role?: string;
  /**
   * 像素被改过（缓冲与 url 不一致）。用途仅剩**界面提示**（图层面板上标「· 已改」）；
   * 草稿按"层 id → 缓冲字节"整体存取，不逐层看这个标记。
   */
  edited?: boolean;
}

/** 画布：输出范围 + 底色。 */
export interface EditorCanvas {
  w: number;
  h: number;
  /** 底色（导出时先铺它；null = 透明） */
  bg: string | null;
}

/** 一份完整的编辑文档（随 nodeState 存档，可重开继续改）。 */
export interface LayerDoc {
  canvas: EditorCanvas;
  /** 自下而上：index 0 = 最底层 */
  layers: EditorLayer[];
  /** 当前选中的图层 id */
  selectedId?: string;
  /** 本次编辑的尺寸轨迹（画布大小 / 图像大小改过才有，见 resizeTrack.ts） */
  resizeTrack?: ResizeTrack;
}

/** 生成图层 id（文档内唯一即可，不需要全局唯一）。 */
export function newLayerId(existing: readonly EditorLayer[] = []): string {
  const used = new Set(existing.map((l) => l.id));
  for (let i = 1; i < 10000; i += 1) {
    const id = `L${i}`;
    if (!used.has(id)) return id;
  }
  return `L${Date.now()}`;
}

/** 空文档：画布尺寸给定，无图层。 */
export function emptyDoc(w: number, h: number): LayerDoc {
  return { canvas: { w: normSide(w), h: normSide(h), bg: null }, layers: [] };
}

function normSide(v: number): number {
  const n = Math.round(Number.isFinite(v) ? v : 0);
  return Math.min(MAX_CANVAS_SIDE, Math.max(1, n));
}

/**
 * 把一张 srcW×srcH 的位图放入画布：**只缩不放**，居中。
 *
 * 为什么不做放大：粘贴一张小图进大画布时按原尺寸放入才对——默认放大等于拿插值糊出来的
 * 像素当内容（用户在画布上看到的是自己放大后的图，不是原图）。想放大是显式操作（拖手柄）。
 */
export function fitRectIntoCanvas(
  srcW: number,
  srcH: number,
  canvas: EditorCanvas
): { x: number; y: number; w: number; h: number } {
  const sw = Math.max(1, srcW);
  const sh = Math.max(1, srcH);
  const scale = Math.min(1, canvas.w / sw, canvas.h / sh);
  const w = Math.max(1, Math.round(sw * scale));
  const h = Math.max(1, Math.round(sh * scale));
  return { x: Math.round((canvas.w - w) / 2), y: Math.round((canvas.h - h) / 2), w, h };
}

/** 追加一层，放在栈顶（返回新文档，原文档不动）。 */
export function addLayer(
  doc: LayerDoc,
  layer: Omit<EditorLayer, "id"> & { id?: string }
): { doc: LayerDoc; layer: EditorLayer } {
  const id = layer.id ?? newLayerId(doc.layers);
  const next: EditorLayer = { ...layer, id };
  return { doc: { ...doc, layers: [...doc.layers, next], selectedId: id }, layer: next };
}

/**
 * 按 id 改一层（浅合并）。**没有实际改动时原样返回同一 doc**（id 不存在，或 patch 每个字段都与
 * 现值 Object.is 相等）——撤销栈靠 `after === before` 判断「这次手势有没有改东西」，空改动不许记撤销。
 */
export function updateLayer(doc: LayerDoc, id: string, patch: Partial<EditorLayer>): LayerDoc {
  const target = doc.layers.find((l) => l.id === id);
  if (!target) return doc;
  const changed = (Object.keys(patch) as (keyof EditorLayer)[]).some((k) => !Object.is(target[k], patch[k]));
  if (!changed) return doc;
  return { ...doc, layers: doc.layers.map((l) => (l.id === id ? { ...l, ...patch } : l)) };
}

/** 按 id 取一层。 */
export function layerById(doc: LayerDoc, id: string | undefined): EditorLayer | undefined {
  if (!id) return undefined;
  return doc.layers.find((l) => l.id === id);
}

/** 选中层不能被像素编辑的原因（null = 可编辑）。锁定不在此列：锁定只禁移动/删除，内容可改。 */
export type EditableIssue = "no-selection" | "hidden";

/**
 * 像素编辑准入判定（单源）：选中层存在且可见才可编辑；否则给出**唯一**原因，
 * 两种情况分开说（没选中 / 被隐藏），文案统一走 `EDITABLE_ISSUE_TEXT`。
 */
export function editableIssueOf(doc: LayerDoc): EditableIssue | null {
  const l = layerById(doc, doc.selectedId);
  if (!l) return "no-selection";
  if (!l.visible) return "hidden";
  return null;
}

/** 准入原因的用户文案（单源）：所有「动不了」的提示都从这里取。 */
export const EDITABLE_ISSUE_TEXT: Record<EditableIssue, string> = {
  get "no-selection"() {
    return msg().misc.image.editableIssue.noSelection;
  },
  get hidden() {
    return msg().misc.image.editableIssue.hidden;
  },
};

/**
 * 锁定层的拒绝文案（单源）：删除、以及作为上层被向下合并吃掉，都属于"让层消失"，一律受锁定约束。
 * `action` 决定文案动词。null = 未锁定，可以做。
 */
export type LockedAction = "delete" | "merge";

export function lockedRefusal(layer: EditorLayer, action: LockedAction): string | null {
  if (!layer.locked) return null;
  const verb = action === "delete" ? msg().misc.image.verbDelete : msg().misc.image.verbMerge;
  return fmt(msg().misc.image.lockedRefusal, { name: layer.name, verb });
}

/**
 * 能不能给这一层挂蒙版（单源：菜单置灰、编辑器添加动作共用）。null = 可挂。
 * - 像素层（含缺省 kind）与智能层：位图与蒙版同尺寸、蒙版随层走，可挂；
 * - 曲线层：只是调整参数，没有像素；
 * - 文字层：位图由属性重排生成，尺寸会变，蒙版会对不上，先栅格化再挂。
 * 「已挂过蒙版」不在这里判（命令侧按 hasMask 自行判断）。
 */
export function maskRefusal(layer: EditorLayer): string | null {
  const kind = layer.kind ?? "pixel";
  if (kind === "pixel" || kind === "smart") return null;
  if (kind === "curve") return msg().misc.image.maskCurve;
  return msg().misc.image.maskText;
}

/**
 * 整层变换（移动 / 缩放 / 斜切位置与大小）的准入（单源）：锁定层不给整层手柄、不许拖动。
 * 返回原层 = 可变换；null = 锁定，不可变换。
 */
export function transformableLayer(layer: EditorLayer | null | undefined): EditorLayer | null {
  return layer && !layer.locked ? layer : null;
}

/** 可编辑的层：存在且可见（像素编辑的准入判据，单源在此；锁定层照常可编辑内容）。 */
export function editableLayer(doc: LayerDoc): EditorLayer | undefined {
  return editableIssueOf(doc) === null ? layerById(doc, doc.selectedId) : undefined;
}

/** 选中的是像素层（绘画/选区/搬层等位图动作的准入判据；曲线层没有像素可编辑）。 */
export function editablePixelLayer(doc: LayerDoc): EditorLayer | undefined {
  const l = editableLayer(doc);
  return l && (l.kind ?? "pixel") === "pixel" ? l : undefined;
}

/** 删一层。 */
export function removeLayer(doc: LayerDoc, id: string): LayerDoc {
  const layers = doc.layers.filter((l) => l.id !== id);
  return { ...doc, layers, selectedId: doc.selectedId === id ? undefined : doc.selectedId };
}

/**
 * 复制一层（副本贴在原层上方，偏移一点，避免完全重合看不出效果）。
 * 副本**不继承** `role`（拆 UI 标记由后端写，「原图」只能有一个）与 `locked`（新副本可自由移动）。
 */
export function duplicateLayer(doc: LayerDoc, id: string, offset = 24): LayerDoc {
  const i = doc.layers.findIndex((l) => l.id === id);
  if (i < 0) return doc;
  const { role: _role, locked: _locked, ...src } = doc.layers[i];
  const copy: EditorLayer = {
    ...src,
    id: newLayerId(doc.layers),
    name: fmt(msg().layerEditor.defaultName.copy, { name: doc.layers[i].name }),
    x: src.x + offset,
    y: src.y + offset,
  };
  const layers = doc.layers.slice();
  layers.splice(i + 1, 0, copy);
  return { ...doc, layers, selectedId: copy.id };
}

/** 层序调整：把某层上移/下移一位（dir=+1 更靠前）。到边界原样返回。 */
export function moveLayerOrder(doc: LayerDoc, id: string, dir: number): LayerDoc {
  const i = doc.layers.findIndex((l) => l.id === id);
  const j = i + dir;
  if (i < 0 || j < 0 || j >= doc.layers.length) return doc;
  const layers = doc.layers.slice();
  [layers[i], layers[j]] = [layers[j], layers[i]];
  return { ...doc, layers };
}

/**
 * 把某层直接挪到数组下标 toIndex（0 = 最底层）。拖动排序用：一次到位，不是逐格交换。
 * 下标越界按边界收；id 不存在或位置没变 → 原样返回同一个 doc（撤销栈靠引用判断有没有改动）。
 */
export function moveLayerToIndex(doc: LayerDoc, id: string, toIndex: number): LayerDoc {
  const from = doc.layers.findIndex((l) => l.id === id);
  if (from < 0) return doc;
  const to = Math.min(doc.layers.length - 1, Math.max(0, toIndex));
  if (to === from) return doc;
  const layers = doc.layers.slice();
  const [moved] = layers.splice(from, 1);
  layers.splice(to, 0, moved);
  return { ...doc, layers };
}

/** 新建空白图层的默认画幅：跟随画布尺寸。 */
export function newBlankLayer(doc: LayerDoc): { doc: LayerDoc; id: string } {
  const id = newLayerId(doc.layers);
  const layer: EditorLayer = {
    id,
    name: fmt(msg().layerEditor.defaultName.layer, { n: id.slice(1) }),
    url: "",
    srcW: doc.canvas.w,
    srcH: doc.canvas.h,
    x: 0,
    y: 0,
    w: doc.canvas.w,
    h: doc.canvas.h,
    opacity: 1,
    visible: true,
    edited: true, // 空白层没有资产；保存时与其它改动层同一条登记路（空画布合成出全透明 PNG 也合法）
  };
  // 空白层放栈顶并选中（PS 同款）
  const after: LayerDoc = { ...doc, layers: [...doc.layers, layer], selectedId: id };
  return { doc: after, id };
}

/**
 * 新建曲线调整图层（栈顶、覆盖整幅画布、恒等曲线）。
 * 它没有像素缓冲——x/y/w/h 只是"作用范围 = 全画布"的声明，装载管线见到 kind=curve 直接跳过拉取。
 */
export function newCurveLayer(doc: LayerDoc): { doc: LayerDoc; id: string } {
  const id = newLayerId(doc.layers);
  const layer: EditorLayer = {
    id,
    kind: "curve",
    name: fmt(msg().layerEditor.defaultName.curve, { n: id.slice(1) }),
    url: "",
    srcW: 0,
    srcH: 0,
    x: 0,
    y: 0,
    w: doc.canvas.w,
    h: doc.canvas.h,
    opacity: 1,
    visible: true,
    curvePoints: identityCurvePoints(),
  };
  const after: LayerDoc = { ...doc, layers: [...doc.layers, layer], selectedId: id };
  return { doc: after, id };
}

/** 向下合并的参数：目标像素缓冲 + 两层的画布信息（合成在 LayerEditor 里做，这里只做文档侧）。 */
export interface MergeDownPlan {
  /** 被合并掉的层（当前选中层）。 */
  topId: string;
  /** 合并进来的下层。 */
  bottomId: string;
  /** 下层合并后的名字（沿用下层名）。 */
  name: string;
}

/** 可向下合并 = 选中层下面还有一层（锁定/隐藏的下层也能接：PS 会先解锁/显示，这里直接允许，像素侧处理）。 */
export function mergeDownPlanOf(doc: LayerDoc): MergeDownPlan | null {
  const i = doc.layers.findIndex((l) => l.id === doc.selectedId);
  if (i <= 0) return null;
  const top = doc.layers[i];
  // 曲线层不参与向下合并（它是参数层没有像素；烙进下层=破坏式，等以后有"栅格化"再做）
  if ((top.kind ?? "pixel") === "curve") return null;
  const bottom = doc.layers[i - 1];
  if ((bottom.kind ?? "pixel") === "curve") return null;
  return { topId: top.id, bottomId: bottom.id, name: bottom.name };
}

/** 合并后的文档：上层移除、下层持有合成结果（位置/尺寸 = 两层内容的外接矩形由像素侧回写）。 */
export function mergeDownDoc(doc: LayerDoc, plan: MergeDownPlan, patch: Partial<EditorLayer>): LayerDoc {
  const layers = doc.layers
    .filter((l) => l.id !== plan.topId)
    .map((l) => (l.id === plan.bottomId ? { ...l, ...patch, edited: true } : l));
  return { ...doc, layers, selectedId: plan.bottomId };
}

/** 向下合并的一侧：层 + 它的像素缓冲 + 参与合成的蒙版（不参与 = undefined）。 */
export interface MergeDownSide {
  layer: EditorLayer;
  buffer: HTMLCanvasElement;
  /** 只有 `maskApplies`（挂了蒙版且未停用）时才给出；停用或没挂蒙版一律 undefined，原像素直接参与。 */
  mask: HTMLCanvasElement | undefined;
}

export type MergeDownSidesResult =
  | { ok: true; top: MergeDownSide; bottom: MergeDownSide }
  | { ok: false; reason: string };

/**
 * 向下合并的输入判定（纯函数）。两层各自独立决定参与合成的像素与蒙版：
 * - 像素缓冲没有 → 拒绝（"还在载入"）；
 * - 蒙版生效但蒙版缓冲没有 → 显式拒绝（有载入失败记录就带上原因），**不当成没蒙版处理**；
 * - 蒙版停用或没挂 → mask 为 undefined，原像素直接参与。
 * 上层蒙版只影响上层，下层蒙版只影响下层；蒙版本身不被合并。
 */
export function mergeDownSidesOf(
  top: EditorLayer,
  bottom: EditorLayer,
  buffers: ReadonlyMap<string, HTMLCanvasElement>,
  masks: ReadonlyMap<string, HTMLCanvasElement>,
  loadErrors: ReadonlyMap<string, string>
): MergeDownSidesResult {
  const pick = (layer: EditorLayer): { ok: true; side: MergeDownSide } | { ok: false; reason: string } => {
    const buffer = buffers.get(layer.id);
    if (!buffer) return { ok: false, reason: fmt(msg().misc.image.mergePixelsLoading, { name: layer.name }) };
    if (!maskApplies(layer)) return { ok: true, side: { layer, buffer, mask: undefined } };
    const mask = masks.get(layer.id);
    if (!mask) {
      const err = loadErrors.get(layer.id);
      return {
        ok: false,
        reason: err
          ? fmt(msg().misc.image.mergeLoadError, { name: layer.name, err })
          : fmt(msg().misc.image.mergeMaskLoading, { name: layer.name }),
      };
    }
    return { ok: true, side: { layer, buffer, mask } };
  };
  const t = pick(top);
  if (!t.ok) return t;
  const b = pick(bottom);
  if (!b.ok) return b;
  return { ok: true, top: t.side, bottom: b.side };
}

/**
 * 合并结果层的属性补丁：两层已按各自蒙版与不透明度烘焙进像素，结果是一张**普通像素层**——
 * 不带蒙版（hasMask/maskDisabled/maskUrl 清空）、不透明度归 1（已烘进像素，不能再叠一次）。
 */
export function mergedBottomPatch(
  rect: { x: number; y: number; w: number; h: number },
  srcW: number,
  srcH: number
): Partial<EditorLayer> {
  return {
    x: rect.x,
    y: rect.y,
    w: rect.w,
    h: rect.h,
    srcW,
    srcH,
    opacity: 1,
    hasMask: false,
    maskDisabled: undefined,
    maskUrl: undefined,
  };
}

/** 命中测试：从上往下找第一个非空、可见、未锁、且矩形含该点的层。曲线层没有像素，不参与命中。 */
export function layerAt(doc: LayerDoc, x: number, y: number): EditorLayer | undefined {
  for (let i = doc.layers.length - 1; i >= 0; i -= 1) {
    const l = doc.layers[i];
    if (!l.visible || l.locked) continue;
    if ((l.kind ?? "pixel") === "curve") continue;
    if (x >= l.x && x <= l.x + l.w && y >= l.y && y <= l.y + l.h) return l;
  }
  return undefined;
}

/** 画布底色预设（透明是独立选项，不在此列）。 */
export const CANVAS_BG_PRESETS: string[] = [
  "#ffffff",
  "#000000",
  "#1a1d26",
  "#808080",
  "#0a84ff",
  "#34c759",
];

/** 构造粘贴进来的图层（给定画布与位图尺寸 → 居中等比放入；大图首次放入自动缩小装下）。 */
export function layerFromPaste(
  doc: LayerDoc,
  url: string,
  name: string,
  srcW: number,
  srcH: number
): { doc: LayerDoc; layer: EditorLayer } {
  const rect = fitRectIntoCanvas(srcW, srcH, doc.canvas);
  return addLayer(doc, {
    name,
    url,
    srcW,
    srcH,
    ...rect,
    opacity: 1,
    visible: true,
  });
}

/** 是否为智能图层（具有独立高清分辨率，非破坏性缩放）。 */
export function isSmartLayer(layer: EditorLayer | undefined): boolean {
  return layer?.kind === "smart";
}

/**
 * 新建智能图层（给定原生高清资产 URL 与分辨率，以及在画布上的定位矩形）。
 */
export function newSmartLayer(
  doc: LayerDoc,
  opts: {
    id?: string;
    name?: string;
    url: string;
    sourceUrl?: string;
    srcW: number;
    srcH: number;
    x: number;
    y: number;
    w: number;
    h: number;
    smartParams?: SmartParams;
  }
): { doc: LayerDoc; layer: EditorLayer } {
  const id = opts.id ?? newLayerId(doc.layers);
  const layer: EditorLayer = {
    id,
    kind: "smart",
    name: opts.name ?? fmt(msg().layerEditor.defaultName.smart, { n: id.slice(1) }),
    url: opts.url,
    sourceUrl: opts.sourceUrl ?? opts.url,
    srcW: opts.srcW,
    srcH: opts.srcH,
    x: opts.x,
    y: opts.y,
    w: opts.w,
    h: opts.h,
    opacity: 1,
    visible: true,
    smartParams: opts.smartParams,
    edited: true,
  };
  const after: LayerDoc = { ...doc, layers: [...doc.layers, layer], selectedId: id };
  return { doc: after, layer };
}

/**
 * 蒙版当下是否参与显影（画布显示 / 取色 / 保存合成的唯一判据）：挂了蒙版且开关没关。
 * 传给下游当修改范围不走这里（那条路只看 hasMask / maskUrl）。
 */
export function maskApplies(layer: Pick<EditorLayer, "hasMask" | "maskDisabled">): boolean {
  return layer.hasMask === true && layer.maskDisabled !== true;
}

/**
 * 蒙版显影开关取反（启用 ↔ 停用）。蒙版数据不动；层不存在或没挂蒙版 = 原样返回同一个 doc。
 * 菜单命令与「Shift+点蒙版缩略图」共用这一个入口。
 */
export function toggleMaskEnabled(doc: LayerDoc, id: string): LayerDoc {
  const layer = doc.layers.find((l) => l.id === id);
  if (!layer || layer.hasMask !== true) return doc;
  return updateLayer(doc, id, { maskDisabled: !layer.maskDisabled });
}

/**
 * 视图标记（无损操作，不进撤销栈）：显隐、锁定、蒙版显影开关。
 *
 * **单源在后端** `Core/Media/LayerDocOps.cs` 的 `ViewFlagKeys` / `OverlayViewFlags`；这里是同一规则的前端镜像，
 * 两边清单必须一致（撤销/重做落地时，结构取步内快照，视图标记取当前文档）。
 */
export const VIEW_FLAG_KEYS = ["visible", "locked", "maskDisabled"] as const;
export type ViewFlagKey = (typeof VIEW_FLAG_KEYS)[number];

/** 一层的视图标记取值（缺省 = 未设，等同 false / 可见；与后端"缺键"口径一致）。 */
export type ViewFlags = Partial<Record<ViewFlagKey, boolean>>;

/** 视图标记补丁：键 = 图层 id，值只含变了的项。与后端 `POST /api/layer-draft/view` 的 layers 同形。 */
export type ViewPatch = Record<string, ViewFlags>;

/**
 * 撤销/重做落地时的视图标记合并（镜像 `LayerDocOps.OverlayViewFlags`，同一规则）。
 * - target：要落的文档（撤销 = 步的 before，重做 = 步的 after），结构整份取它；
 * - current：当前文档，视图标记的来源；
 * - stepBefore / stepAfter：被撤销/重做的那一步的两份快照。
 * 逐层、逐标记：这一步自己改过该标记 → 取 target 的值；没动过 → 取 current 的值（撤销笔刷不撤显隐）。
 * current 上没有的标记（undefined）覆盖后同样是 undefined（= 删键）。无变化时原样返回 target。
 * 本地撤销/重做（没挂草稿）走这一口径；草稿后端的撤销结果已由后端合并好，前端直接取用。
 */
export function overlayViewFlags(target: LayerDoc, current: LayerDoc, stepBefore: LayerDoc, stepAfter: LayerDoc): LayerDoc {
  const cur = new Map(current.layers.map((l) => [l.id, l] as const));
  const before = new Map(stepBefore.layers.map((l) => [l.id, l] as const));
  const after = new Map(stepAfter.layers.map((l) => [l.id, l] as const));
  let changed = false;
  const layers = target.layers.map((layer) => {
    const src = cur.get(layer.id);
    if (!src) return layer;
    const b = before.get(layer.id);
    const a = after.get(layer.id);
    let touched = false;
    const next: EditorLayer = { ...layer };
    // 标记缺省时整键为 undefined（= 删键）：这里按可选字段写，不改 EditorLayer 的必填类型
    const flags: ViewFlags = next;
    for (const key of VIEW_FLAG_KEYS) {
      // 这一步自己改过该标记：保留 target 的值（撤销 = 回到改之前的值）
      if (b?.[key] !== a?.[key]) continue;
      if (layer[key] === src[key]) continue;
      flags[key] = src[key];
      touched = true;
    }
    if (!touched) return layer;
    changed = true;
    return next;
  });
  return changed ? { ...target, layers } : target;
}

/**
 * 两份文档之间视图标记的差异（只列出变了的层与键；未设的标记按 false 落在补丁里）。
 * 无损操作提交时用它生成要持久化的补丁。结构（层增删、像素、名字、顺序）不在这里比较——调用方保证只改了视图标记。
 */
export function viewPatchOf(before: LayerDoc, after: LayerDoc): ViewPatch {
  const prev = new Map(before.layers.map((l) => [l.id, l] as const));
  const patch: ViewPatch = {};
  for (const layer of after.layers) {
    const old = prev.get(layer.id);
    if (!old) continue;
    const diff: ViewFlags = {};
    for (const key of VIEW_FLAG_KEYS) {
      if (old[key] !== layer[key]) diff[key] = layer[key] ?? false;
    }
    if (Object.keys(diff).length > 0) patch[layer.id] = diff;
  }
  return patch;
}

/**
 * 栅格化智能图层：固化为当前画布尺寸的普通 pixel 图层（纯数据更新）。
 */
export function rasterizeSmartLayerDoc(doc: LayerDoc, id: string): LayerDoc {
  const target = layerById(doc, id);
  if (!target) return doc;
  return updateLayer(doc, id, {
    kind: "pixel",
    sourceUrl: undefined,
    smartParams: undefined,
    srcW: Math.max(1, Math.round(target.w)),
    srcH: Math.max(1, Math.round(target.h)),
    edited: true,
  });
}
