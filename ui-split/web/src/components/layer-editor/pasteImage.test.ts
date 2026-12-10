import { afterEach, describe, expect, it } from "vitest";
import {
  claimPasteOwner,
  decidePaste,
  imageFileFromClipboardData,
  isEditableTarget,
  isTopPasteOwner,
  releasePasteOwner,
  type ClipboardDataLike,
} from "./pasteImage";

/** 节点环境没有 DOM：用只带所需字段的假对象代替 File / DataTransfer 项。 */
const fakeFile = (type: string) => ({ type, name: "clip" }) as unknown as File;
const fileItem = (type: string, file: File | null = fakeFile(type)) => ({
  kind: "file",
  type,
  getAsFile: () => file,
});
const textItem = { kind: "string", type: "text/plain", getAsFile: () => null };
const dataOf = (...items: unknown[]): ClipboardDataLike => ({ items: items as ClipboardDataLike["items"] });

describe("isEditableTarget：输入框目标时编辑器不接管粘贴", () => {
  it("INPUT / TEXTAREA / contentEditable 为可编辑", () => {
    expect(isEditableTarget({ tagName: "INPUT" })).toBe(true);
    expect(isEditableTarget({ tagName: "TEXTAREA" })).toBe(true);
    expect(isEditableTarget({ tagName: "DIV", isContentEditable: true })).toBe(true);
  });

  it("普通元素、body、空目标都不可编辑", () => {
    expect(isEditableTarget({ tagName: "BODY", isContentEditable: false })).toBe(false);
    expect(isEditableTarget({ tagName: "CANVAS" })).toBe(false);
    expect(isEditableTarget(null)).toBe(false);
    expect(isEditableTarget(undefined)).toBe(false);
  });
});

describe("imageFileFromClipboardData：从 clipboardData 取图片", () => {
  it("有图片项：返回它的 File（忽略前面的文字项）", () => {
    const f = fakeFile("image/png");
    expect(imageFileFromClipboardData(dataOf(textItem, fileItem("image/png", f)))).toBe(f);
  });

  it("只有文字：返回 null（不是错误）", () => {
    expect(imageFileFromClipboardData(dataOf(textItem))).toBeNull();
  });

  it("没有 items / clipboardData 为空：返回 null", () => {
    expect(imageFileFromClipboardData(null)).toBeNull();
    expect(imageFileFromClipboardData({})).toBeNull();
  });

  it("图片项拿不到文件：显式报错，不静默当成没图", () => {
    expect(() => imageFileFromClipboardData(dataOf(fileItem("image/png", null)))).toThrow(/image\/png.*读取失败/);
  });
});

describe("decidePaste：粘贴决策", () => {
  it("焦点在输入框：skip（不吞、不贴）", () => {
    expect(decidePaste(dataOf(fileItem("image/png")), { tagName: "INPUT" })).toEqual({ kind: "skip" });
  });

  it("剪贴板里没有图片：none（调用方提示「剪贴板里没有图片」）", () => {
    expect(decidePaste(dataOf(textItem), { tagName: "BODY" })).toEqual({ kind: "none" });
  });

  it("有图片：image，带回那个 File", () => {
    const f = fakeFile("image/jpeg");
    const d = decidePaste(dataOf(fileItem("image/jpeg", f)), { tagName: "BODY" });
    expect(d).toEqual({ kind: "image", file: f });
  });

  it("输入框优先：即便剪贴板有图也 skip", () => {
    expect(decidePaste(dataOf(fileItem("image/png")), { tagName: "TEXTAREA" }).kind).toBe("skip");
  });
});

describe("活动编辑器栈：最上层（后挂载且仍开着）的那个处理粘贴", () => {
  const tokens: object[] = [];
  afterEach(() => {
    for (const t of tokens.splice(0)) releasePasteOwner(t);
  });

  it("单个编辑器：它是栈顶", () => {
    const a = {};
    tokens.push(a);
    claimPasteOwner(a);
    expect(isTopPasteOwner(a)).toBe(true);
  });

  it("两个编辑器：后挂载者是栈顶，前者不处理", () => {
    const a = {};
    const b = {};
    tokens.push(a, b);
    claimPasteOwner(a);
    claimPasteOwner(b);
    expect(isTopPasteOwner(b)).toBe(true);
    expect(isTopPasteOwner(a)).toBe(false);
  });

  it("栈顶卸载后，前一个编辑器重新成为栈顶", () => {
    const a = {};
    const b = {};
    tokens.push(a, b);
    claimPasteOwner(a);
    claimPasteOwner(b);
    releasePasteOwner(b);
    expect(isTopPasteOwner(a)).toBe(true);
  });

  it("没有任何编辑器挂载：没有栈顶", () => {
    const a = {};
    expect(isTopPasteOwner(a)).toBe(false);
  });
});
