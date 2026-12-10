/**
 * 像素源载入（url → 位图/canvas）：**纯图像域**，不需要节点/画布/项目任何知识。
 *
 * 归在 image/ 而不是 graph/：判据是"这个函数知不知道节点"——这里只是取字节、解码、铺进 canvas。
 * （它曾经寄居在 `graph/gridSplitSource.ts`，那是给宫格切分顺手写下的历史位置；按域归位后
 *  graph 侧只保留"从节点解析源图 URL"那半——那半才需要 NodeState/projectId。）
 *
 * **失败一律抛出可读原因，绝不静默返回 null**：静默失败的后果是"画布空白 + 界面无提示 +
 * 连请求记录都没有"，比直接报错难查得多（实测踩过：图层一直显示"载入中"，实为走了显示图的静默载入器）。
 */

import { msg } from "../i18n/messages";
import { fmt } from "../i18n/format";

/** fetch → ImageBitmap（同源/代理均可；避开 display img 的 canvas 污染）。 */
export async function fetchImageBitmap(url: string): Promise<ImageBitmap> {
  const res = await fetch(url);
  if (!res.ok) throw new Error(fmt(msg().misc.image.sourceReadFailed, { status: res.status, url }));
  const blob = await res.blob();
  if (!blob.size) throw new Error(msg().misc.image.sourceEmpty);
  return createImageBitmap(blob);
}

/** 位图 → 新的 canvas 缓冲（每次调用产出独立一份：共享同一个 canvas 会让两层互相改）。 */
export function canvasFromBitmap(bitmap: ImageBitmap): HTMLCanvasElement {
  const canvas = document.createElement("canvas");
  canvas.width = Math.max(1, bitmap.width);
  canvas.height = Math.max(1, bitmap.height);
  const ctx = canvas.getContext("2d");
  if (!ctx) throw new Error(msg().misc.image.canvas2dUnavailable);
  ctx.imageSmoothingEnabled = false;
  ctx.drawImage(bitmap, 0, 0);
  return canvas;
}

/** 像素源 URL → 缓冲 canvas（像素类动作的通用载入入口）。 */
export async function loadPixelCanvas(url: string): Promise<HTMLCanvasElement> {
  const bitmap = await fetchImageBitmap(url);
  try {
    return canvasFromBitmap(bitmap);
  } finally {
    bitmap.close();
  }
}
