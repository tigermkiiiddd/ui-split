import { describe, expect, it } from "vitest";
import {
  bytesToBase64,
  draftBlobFetchUrl,
  draftBlobHashOfFetchUrl,
  draftBlobHashOfRef,
  draftBlobRef,
  draftRedoDepth,
  draftScopeQuery,
  draftUndoDepth,
} from "./layerDraft";

const SCOPE = { screenId: "scr_1", versionKey: "v-abc" };
const HASH = "0123456789abcdef";

describe("草稿像素块引用（存储形态 ↔ 编辑器直链）", () => {
  it("存储引用 draft-blob:<hash> 可解析回 hash", () => {
    expect(draftBlobRef(HASH)).toBe("draft-blob:0123456789abcdef");
    expect(draftBlobHashOfRef(draftBlobRef(HASH))).toBe(HASH);
  });

  it("非法 hash / 非草稿引用一律返回 null（不拿脏串去拉字节）", () => {
    expect(draftBlobHashOfRef("draft-blob:XYZ")).toBeNull();
    expect(draftBlobHashOfRef("draft-blob:0123")).toBeNull();
    expect(draftBlobHashOfRef("/api/gen?id=abc")).toBeNull();
    expect(draftBlobHashOfRef(undefined)).toBeNull();
  });

  it("编辑器直链与 hash 双向可逆，且限定在界面范围内", () => {
    const url = draftBlobFetchUrl(SCOPE, HASH);
    expect(url.startsWith("/api/layer-draft/blob?")).toBe(true);
    const q = new URL(url, "http://x").searchParams;
    expect(q.get("screenId")).toBe("scr_1");
    expect(draftBlobHashOfFetchUrl(url)).toBe(HASH);
  });

  it("资产直链不是草稿直链", () => {
    expect(draftBlobHashOfFetchUrl("/api/gen?id=abc")).toBeNull();
    expect(draftBlobHashOfFetchUrl(null)).toBeNull();
  });
});

describe("草稿键与深度", () => {
  it("键串走 query，两个键参数齐全（与后端 TryReadDraftKey 同口径）", () => {
    const q = new URLSearchParams(draftScopeQuery(SCOPE));
    expect(q.get("screenId")).toBe("scr_1");
    expect(q.get("versionKey")).toBe("v-abc");
  });

  it("游标 = 已应用步数：撤销深度 = 游标，重做深度 = 总步数 - 游标", () => {
    expect(draftUndoDepth(0)).toBe(0);
    expect(draftUndoDepth(3)).toBe(3);
    expect(draftRedoDepth(3, 5)).toBe(2);
    expect(draftRedoDepth(5, 5)).toBe(0);
  });
});

describe("bytesToBase64", () => {
  it("与标准 base64 一致（跨 0x8000 分块边界也正确）", () => {
    const small = new Uint8Array([72, 105, 33]).buffer;
    expect(bytesToBase64(small)).toBe(btoa("Hi!"));
    const big = new Uint8Array(0x8000 * 2 + 17);
    for (let i = 0; i < big.length; i += 1) big[i] = i % 251;
    const expected = btoa(String.fromCharCode(...big));
    expect(bytesToBase64(big.buffer)).toBe(expected);
  });
});
