import { describe, expect, it } from "vitest";
import { createHistory } from "./layerHistory";

/**
 * 撤销栈回归。栈序错乱的表现是"撤销跳到两步前"或"重做弹出的是别的步骤"，
 * 不报错、只看截图看不出来，所以逐条钉。
 */

interface Entry {
  id: string;
  bytes: number;
}

function makeHistory(maxSteps = 50, maxBytes = 1000) {
  return createHistory<Entry>({ maxSteps, maxBytes, sizeOf: (e) => e.bytes });
}

const e = (id: string, bytes = 10): Entry => ({ id, bytes });

describe("栈序", () => {
  it("撤销后进先出，重做按原序回放", () => {
    const h = makeHistory();
    h.push(e("a"));
    h.push(e("b"));
    h.push(e("c"));
    expect(h.undo()?.id).toBe("c");
    expect(h.undo()?.id).toBe("b");
    expect(h.redo()?.id).toBe("b");
    expect(h.redo()?.id).toBe("c");
    expect(h.canRedo()).toBe(false);
  });

  it("空栈撤销/重做返回 undefined", () => {
    const h = makeHistory();
    expect(h.undo()).toBeUndefined();
    expect(h.redo()).toBeUndefined();
    expect(h.canUndo()).toBe(false);
  });

  it("推入新步骤清空重做分支（分叉不能留着）", () => {
    const h = makeHistory();
    h.push(e("a"));
    h.push(e("b"));
    h.undo();
    expect(h.canRedo()).toBe(true);
    h.push(e("c"));
    expect(h.canRedo()).toBe(false);
    expect(h.undo()?.id).toBe("c");
    expect(h.undo()?.id).toBe("a");
  });

  it("depth 与 canUndo/canRedo 同步", () => {
    const h = makeHistory();
    h.push(e("a"));
    h.push(e("b"));
    expect(h.depth()).toEqual({ undo: 2, redo: 0 });
    h.undo();
    expect(h.depth()).toEqual({ undo: 1, redo: 1 });
    h.reset();
    expect(h.depth()).toEqual({ undo: 0, redo: 0 });
  });
});

describe("预算淘汰", () => {
  it("超过步数上限丢最旧", () => {
    const h = makeHistory(3, 1e9);
    for (const id of ["a", "b", "c", "d"]) h.push(e(id));
    expect(h.depth().undo).toBe(3);
    // a 已被丢：连撤三次都到不了 a
    expect(h.undo()?.id).toBe("d");
    expect(h.undo()?.id).toBe("c");
    expect(h.undo()?.id).toBe("b");
    expect(h.canUndo()).toBe(false);
  });

  it("超过字节上限丢最旧，且至少保留一步（大快照不能把栈清空）", () => {
    const h = makeHistory(50, 100);
    h.push(e("a", 60));
    h.push(e("b", 60));
    // 120 > 100 → 丢 a，留 b
    expect(h.depth().undo).toBe(1);
    expect(h.undo()?.id).toBe("b");
  });

  it("单条目就超预算时仍保留它（宁可不撤销历史，也要留住这一步）", () => {
    const h = makeHistory(50, 10);
    h.push(e("huge", 999));
    expect(h.canUndo()).toBe(true);
    expect(h.undo()?.id).toBe("huge");
  });

  it("撤销后字节量正确减少（不会越撤越紧）", () => {
    const h = makeHistory(50, 100);
    h.push(e("a", 30));
    h.push(e("b", 30));
    h.push(e("c", 30));
    expect(h.depth().undo).toBe(3); // 90 ≤ 100
    h.undo();
    h.push(e("d", 30)); // 60 + 30 = 90 仍然放得下，不该再淘汰
    expect(h.depth().undo).toBe(3);
  });
});
