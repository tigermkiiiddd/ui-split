import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { maskedRegion } from "./maskedRegion";

/**
 * 蒙版裁切口径：产出是缓冲原分辨率（sw×sh）的片段，源区原样 1:1 拷入、蒙版按比例对齐——
 * 调用方再用与无蒙版相同的「源矩形 → 目标矩形」铺出去，开关蒙版就不会让像素换落点。
 */

type Op = { src: string; composite: string; args: number[] };
let ops: Op[] = [];
let fills: number[][] = [];

function stubCanvas(label = "", width = 0, height = 0): HTMLCanvasElement {
  const ctx = {
    globalCompositeOperation: "source-over",
    imageSmoothingEnabled: true,
    fillStyle: "",
    fillRect: (...a: number[]) => fills.push(a),
    drawImage(src: { label?: string }, ...args: number[]) {
      ops.push({ src: src.label ?? "", composite: ctx.globalCompositeOperation, args });
    },
  };
  return { width, height, label, getContext: () => ctx } as unknown as HTMLCanvasElement;
}

beforeEach(() => {
  ops = [];
  fills = [];
  vi.stubGlobal("document", { createElement: () => stubCanvas("out") });
});
afterEach(() => vi.unstubAllGlobals());

describe("maskedRegion", () => {
  it("产出 = 源区大小（缓冲像素，不随屏幕缩放）；源区 1:1 拷入，蒙版同尺寸时同一块源区 destination-in", () => {
    const buf = stubCanvas("buf", 100, 80);
    const mask = stubCanvas("mask", 100, 80);
    const out = maskedRegion(buf, mask, 10, 20, 30, 40);
    expect([out.width, out.height]).toEqual([30, 40]);
    expect(ops).toEqual([
      { src: "buf", composite: "source-over", args: [10, 20, 30, 40, 0, 0, 30, 40] },
      { src: "mask", composite: "destination-in", args: [10, 20, 30, 40, 0, 0, 30, 40] },
    ]);
  });

  it("蒙版与缓冲尺寸不同：按比例取蒙版对应区域拉伸对齐", () => {
    const buf = stubCanvas("buf", 100, 80);
    const mask = stubCanvas("mask", 50, 40);
    maskedRegion(buf, mask, 10, 20, 30, 40);
    expect(ops[1]).toEqual({ src: "mask", composite: "destination-in", args: [5, 10, 15, 20, 0, 0, 30, 40] });
  });

  it("纯色铺底 + destination-out（蒙版编辑态的绿色遮罩）：不取缓冲像素", () => {
    const buf = stubCanvas("buf", 100, 80);
    const mask = stubCanvas("mask", 100, 80);
    maskedRegion(buf, mask, 0, 0, 100, 80, { fill: "#1b663b", op: "destination-out" });
    expect(fills).toEqual([[0, 0, 100, 80]]);
    expect(ops).toEqual([{ src: "mask", composite: "destination-out", args: [0, 0, 100, 80, 0, 0, 100, 80] }]);
  });
});
