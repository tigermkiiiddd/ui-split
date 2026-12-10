import type { EditorLayer, LayerDoc } from "../../image/layerDoc";

/**
 * 像素缓冲复用判定（纯函数，无 DOM / React）。
 *
 * 背景：`replaceDoc`（草稿回源 / 撤销重做 / 外部 agent 采用结果）以前一律清空全部缓冲再重载，
 * 批量采用时每一步都让二十几层重新下载解码，画布一闪一闪。现在按层判定：像素来源没变、本地没有未落盘编辑的层，
 * 直接沿用旧缓冲（同一个 canvas 对象）；只有新增或来源变了的层才重载。
 *
 * 判定依据是「决定像素从哪里载入」的字段，任一不同即视为来源变了：
 *
 * | 对象 | 字段 | 为什么要比 |
 * | --- | --- | --- |
 * | 位图缓冲 | `kind`（缺省 pixel） | 层种类不同，载入规则与是否有像素不同 |
 * | 位图缓冲 | `url` | 普通层的位图来源；**文字层**重渲染时换的也是 url（`useTextLayer` 落层/改参都换 url） |
 * | 位图缓冲 | `sourceUrl` | **智能图层**载入优先拉 sourceUrl（高清原图），与 url 不同源 |
 * | 蒙版缓冲 | `hasMask` | 有没有蒙版（没有则缓冲无意义） |
 * | 蒙版缓冲 | `maskUrl` | 蒙版的载入来源（保存后的落点） |
 *
 * 另有一条不属于来源字段、却决定能否复用的规则：`edited`（像素/蒙版被本地改过、尚未落盘）。
 * 有未落盘编辑的层即使来源没变也必须重载——它的缓冲与文档 url 本来就不一致，沿用/重载的语义要以保存为准，
 * 保守起见一律重载（与改造前行为一致，不会更糟）。
 *
 * 注意：`edited` 只看**旧的本地文档**（调用方传入的 prev），不看新文档里服务端回来的标记。
 */

/** 位图来源是否变了（kind / url / sourceUrl 任一不同）。 */
export function bitmapSourceChanged(prev: EditorLayer, next: EditorLayer): boolean {
  return (
    (prev.kind ?? "pixel") !== (next.kind ?? "pixel") ||
    prev.url !== next.url ||
    prev.sourceUrl !== next.sourceUrl
  );
}

/** 蒙版来源是否变了（hasMask / maskUrl 任一不同）。 */
export function maskSourceChanged(prev: EditorLayer, next: EditorLayer): boolean {
  return !!prev.hasMask !== !!next.hasMask || prev.maskUrl !== next.maskUrl;
}

/** 位图缓冲能否沿用：旧层存在、没有本地未落盘编辑、来源未变。 */
export function canReuseBitmap(prev: EditorLayer | undefined, next: EditorLayer): boolean {
  return !!prev && !prev.edited && !bitmapSourceChanged(prev, next);
}

/** 蒙版缓冲能否沿用：新旧两侧都挂着蒙版、没有本地未落盘编辑、蒙版来源未变。 */
export function canReuseMask(prev: EditorLayer | undefined, next: EditorLayer): boolean {
  return !!prev && !prev.edited && !!prev.hasMask && !!next.hasMask && !maskSourceChanged(prev, next);
}

/**
 * 整文档替换时保留哪些像素缓冲。
 *
 * - 位图：`canReuseBitmap` 通过且旧缓冲存在 → 沿用。
 * - 蒙版：`restoredMasks`（草稿恢复等路径显式给的）优先，原样采用；否则 `canReuseMask` 通过且旧蒙版存在 → 沿用。
 * - 新文档里已不存在的层、来源变了的层，都不进返回值（即释放 / 待重载）。
 *
 * 返回的是新 Map；缓冲 canvas 对象本身是同一个引用（调用方据此不会因替换而闪烁）。
 */
export function retainPixelBuffers(args: {
  prev: LayerDoc;
  next: LayerDoc;
  buffers: ReadonlyMap<string, HTMLCanvasElement>;
  masks: ReadonlyMap<string, HTMLCanvasElement>;
  restoredMasks?: ReadonlyMap<string, HTMLCanvasElement>;
}): { buffers: Map<string, HTMLCanvasElement>; masks: Map<string, HTMLCanvasElement> } {
  const prevById = new Map(args.prev.layers.map((l) => [l.id, l] as const));
  const buffers = new Map<string, HTMLCanvasElement>();
  const masks = new Map<string, HTMLCanvasElement>();
  for (const next of args.next.layers) {
    const prev = prevById.get(next.id);
    const buf = args.buffers.get(next.id);
    if (buf && canReuseBitmap(prev, next)) buffers.set(next.id, buf);

    const restored = args.restoredMasks?.get(next.id);
    if (restored) {
      masks.set(next.id, restored);
      continue;
    }
    const mask = args.masks.get(next.id);
    if (mask && canReuseMask(prev, next)) masks.set(next.id, mask);
  }
  return { buffers, masks };
}

/**
 * 新文档里哪些层的蒙版可以不用重新下载（`applyDraft` 据此跳过 loadPixelCanvas）。
 * 与 `retainPixelBuffers` 的蒙版分支同一判据，避免两处口径各写一份。
 */
export function maskReusableIds(args: {
  prev: LayerDoc;
  next: LayerDoc;
  masks: ReadonlyMap<string, HTMLCanvasElement>;
}): ReadonlySet<string> {
  const prevById = new Map(args.prev.layers.map((l) => [l.id, l] as const));
  const ids = new Set<string>();
  for (const next of args.next.layers) {
    if (args.masks.has(next.id) && canReuseMask(prevById.get(next.id), next)) ids.add(next.id);
  }
  return ids;
}
