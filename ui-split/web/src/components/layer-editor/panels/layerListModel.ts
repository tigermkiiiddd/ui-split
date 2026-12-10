import { updateLayer, type LayerDoc } from "../../../image/layerDoc";

/**
 * 图层面板的纯计算（不碰 DOM、不碰 React）：
 * 显示顺序 ↔ 数组下标、指针 Y → 行号 / 插入缝、眼睛批量设置、独显与恢复。
 * 组件只负责把指针坐标喂进来、把结果写回文档，换算规则全在这里并有单测。
 */

/**
 * 面板对编辑器文档的写入口。
 * - view：无损视图标记（显隐 / 锁定 / 蒙版开关）——立即生效、不进撤销栈、落草稿；眼睛拖扫每一格都走它；
 * - commit：结构性的一次性编辑，立即进历史（一条撤销）。
 */
export interface DocEdit {
  view: (mutate: (d: LayerDoc) => LayerDoc) => void;
  commit: (mutate: (d: LayerDoc) => LayerDoc) => void;
}

/** 显示顺序的图层 id：栈顶在上，即 doc.layers（底→顶）的逆序。 */
export function displayIdsOf(doc: LayerDoc): string[] {
  return doc.layers.map((l) => l.id).reverse();
}

/** 列表内容坐标系里的 Y（已减去列表顶、加上滚动量）落在第几行（显示序，0 = 栈顶行）；越界按首尾收。 */
export function rowIndexAtY(offsetY: number, rowH: number, count: number): number {
  if (count <= 0) return 0;
  return Math.min(count - 1, Math.max(0, Math.floor(offsetY / rowH)));
}

/** 离哪条缝最近：0 = 栈顶行上方，count = 最后一行下方；行的中线是两条缝的分界。 */
export function slotAtY(offsetY: number, rowH: number, count: number): number {
  return Math.min(count, Math.max(0, Math.round(offsetY / rowH)));
}

/** 两个行号之间（含两端）的所有行号，升序；快速划过时用它补齐中间被跳过的行。 */
export function rowsBetween(a: number, b: number): number[] {
  const lo = Math.min(a, b);
  const hi = Math.max(a, b);
  const out: number[] = [];
  for (let i = lo; i <= hi; i += 1) out.push(i);
  return out;
}

/**
 * 把「第 slot 条缝」换算成 doc.layers 的目标下标。
 * from = 被拖层当前的数组下标；缝按**拖动前**的显示序编号（0..count）。
 * 缝在自己上沿或下沿 = 没动，返回的目标下标就等于 from。
 */
export function targetIndexOfSlot(slot: number, count: number, from: number): number {
  const displayIndex = count - 1 - from;
  const newDisplay = slot > displayIndex ? slot - 1 : slot;
  return count - 1 - newDisplay;
}

/** 把一批层的显隐设成同一个值；本来就一致 / id 不存在 = 原样返回同一个 doc（撤销栈靠引用判断有没有改动）。 */
export function setLayersVisible(doc: LayerDoc, ids: readonly string[], visible: boolean): LayerDoc {
  let next = doc;
  for (const id of ids) next = updateLayer(next, id, { visible });
  return next;
}

/**
 * 独显备忘：Alt+点眼睛时记下的两份显隐表。
 * before = 独显之前各层的显隐；after = 独显之后各层的显隐（用来判断期间有没有人动过）。
 */
export interface SoloMemo {
  id: string;
  before: ReadonlyMap<string, boolean>;
  after: ReadonlyMap<string, boolean>;
}

function visibilityOf(doc: LayerDoc): Map<string, boolean> {
  return new Map(doc.layers.map((l) => [l.id, l.visible]));
}

/**
 * Alt+点眼睛：
 * - 同一层、且独显之后没有任何（备忘里已有的）层的显隐被改过 → 恢复独显前各层的显隐；
 * - 否则对这一层做独显（只留它可见），并记下备忘。
 * 本来就只有这一层可见时独显不产生变化，也就不留备忘（否则下一次 Alt+点会「恢复」出一个谁也没做过的状态）。
 * 独显之后才新增的层不在备忘里：不参与「被改过」的比较，恢复时保持原样。
 */
export function toggleSolo(
  doc: LayerDoc,
  id: string,
  memo: SoloMemo | null
): { doc: LayerDoc; memo: SoloMemo | null } {
  const now = visibilityOf(doc);
  if (memo && memo.id === id && doc.layers.some((l) => l.id === id)) {
    const untouched = [...memo.after].every(([lid, v]) => !now.has(lid) || now.get(lid) === v);
    if (untouched) {
      let restored = doc;
      for (const [lid, v] of memo.before) restored = setLayersVisible(restored, [lid], v);
      return { doc: restored, memo: null };
    }
  }
  if (!now.has(id)) return { doc, memo: null };
  let soloed = doc;
  for (const l of doc.layers) soloed = setLayersVisible(soloed, [l.id], l.id === id);
  if (soloed === doc) return { doc, memo: null };
  return { doc: soloed, memo: { id, before: now, after: visibilityOf(soloed) } };
}
