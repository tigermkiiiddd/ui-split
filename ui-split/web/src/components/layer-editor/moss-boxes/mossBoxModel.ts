/**
 * MOSS 框的纯函数改动（无 React）：增 / 删 / 上下层 / 改字段。
 * 数据形状全部走 `image/mossJson.ts`（LayoutDoc / LayoutItem / newItem），这里只决定「怎么改 items」。
 * 新建元素自动分配不冲突的 `mNN` id；编辑/移动/调层序全程保留 `item.id`。
 */

import {
  newItem,
  type LayoutDoc,
  type LayoutItem,
  type LayoutLabel,
  type LayoutRect,
} from "../../../image/mossJson";

/** 追加一块（顶层）；分配不冲突的 mNN id，返回新文档与新块序号。rect 缺省用 newItem 的居中默认框。 */
export function addBox(doc: LayoutDoc, label: LayoutLabel, rect?: LayoutRect): { doc: LayoutDoc; index: number } {
  const items = doc.items;
  const item: LayoutItem = newItem(doc, label, rect);
  return { doc: { ...doc, items: [...items, item] }, index: items.length };
}

export function removeBox(doc: LayoutDoc, index: number): LayoutDoc {
  return { ...doc, items: doc.items.filter((_, k) => k !== index) };
}

/** 层级上下移（dir=+1 往上层/序列后，-1 往下）；越界不动。全程保留每个元素的 id。返回新文档与新序号。 */
export function moveBoxLayer(doc: LayoutDoc, index: number, dir: -1 | 1): { doc: LayoutDoc; index: number } {
  const items = [...doc.items];
  const j = index + dir;
  if (index < 0 || j < 0 || j >= items.length) return { doc, index };
  [items[index], items[j]] = [items[j], items[index]];
  return { doc: { ...doc, items }, index: j };
}

/** 局部更新某块字段；始终保留原有 id，绝不因编辑丢失。 */
export function patchBox(doc: LayoutDoc, index: number, patch: Partial<Omit<LayoutItem, "id">>): LayoutDoc {
  return {
    ...doc,
    items: doc.items.map((it, k) => (k === index ? { ...it, ...patch, id: it.id } : it)),
  };
}
