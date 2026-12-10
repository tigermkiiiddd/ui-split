import { fmt, msg } from "../../i18n/messages";

/**
 * 图像编辑器的粘贴决策（纯函数，不碰 DOM 与 React，便于单元测试）。
 *
 * 粘贴来源 = 系统剪贴板，经浏览器原生 `paste` 事件的 `clipboardData` 读取。
 * Ctrl+V 的 keydown 不在编辑器里 preventDefault，浏览器才会派发 paste 事件。
 */

/** 最小形状：只用到 items 的 kind/type/getAsFile，便于测试时传入假对象。 */
export interface ClipboardItemLike {
  kind: string;
  type: string;
  getAsFile: () => File | null;
}
export interface ClipboardDataLike {
  items?: ArrayLike<ClipboardItemLike> | null;
}

/**
 * 事件目标是文本输入（INPUT/TEXTAREA/contentEditable）时返回 true：
 * 这种情况下粘贴归输入框，编辑器不处理，文字照常粘贴。
 */
export function isEditableTarget(target: unknown): boolean {
  if (!target || typeof target !== "object") return false;
  const t = target as { tagName?: unknown; isContentEditable?: unknown };
  if (t.tagName === "INPUT" || t.tagName === "TEXTAREA") return true;
  return t.isContentEditable === true;
}

/**
 * 从 clipboardData 取第一张图片文件。没有图片项返回 null。
 * 图片项存在但拿不到文件（getAsFile 为空）= 显式报错，不静默当成"没图"。
 */
export function imageFileFromClipboardData(data: ClipboardDataLike | null | undefined): File | null {
  if (!data || !data.items) return null;
  for (const item of Array.from(data.items)) {
    if (item.kind !== "file" || !item.type.startsWith("image/")) continue;
    const file = item.getAsFile();
    if (!file) throw new Error(fmt(msg().layerEditor.paste.readFailed, { type: item.type }));
    return file;
  }
  return null;
}

export type PasteDecision =
  /** 焦点在文本输入里：编辑器不处理，交给浏览器原生粘贴 */
  | { kind: "skip" }
  /** 剪贴板里没有图片 */
  | { kind: "none" }
  /** 取到一张图片，按原像素落成新图层 */
  | { kind: "image"; file: File };

export function decidePaste(data: ClipboardDataLike | null | undefined, target: unknown): PasteDecision {
  if (isEditableTarget(target)) return { kind: "skip" };
  const file = imageFileFromClipboardData(data);
  return file ? { kind: "image", file } : { kind: "none" };
}

/* ===== 活动编辑器：同时开着多个编辑器时，只由最上层（最后挂载、仍开着）的那个处理粘贴 ===== */

const pasteOwners: object[] = [];

/** 编辑器挂载时登记（后挂载者在栈顶）。 */
export function claimPasteOwner(token: object): void {
  if (!pasteOwners.includes(token)) pasteOwners.push(token);
}

/** 编辑器卸载时注销；其余编辑器不受影响。 */
export function releasePasteOwner(token: object): void {
  const i = pasteOwners.indexOf(token);
  if (i >= 0) pasteOwners.splice(i, 1);
}

/** 只有栈顶的编辑器处理 paste，避免多个编辑器同时贴两次。 */
export function isTopPasteOwner(token: object): boolean {
  return pasteOwners.length > 0 && pasteOwners[pasteOwners.length - 1] === token;
}
