import { describe, expect, it } from "vitest";
import { addLayer, emptyDoc, updateLayer, type LayerDoc } from "../../../image/layerDoc";
import {
  displayIdsOf,
  rowIndexAtY,
  rowsBetween,
  setLayersVisible,
  slotAtY,
  targetIndexOfSlot,
  toggleSolo,
} from "./layerListModel";

/** 图层面板的纯计算：显示顺序 / 指针 Y 换算 / 插入缝 / 眼睛批量设置 / 独显与恢复。 */

function docOf(spec: { id: string; visible?: boolean }[]): LayerDoc {
  let doc = emptyDoc(10, 10);
  for (const s of spec) {
    doc = addLayer(doc, {
      id: s.id,
      name: s.id,
      url: "",
      srcW: 1,
      srcH: 1,
      x: 0,
      y: 0,
      w: 1,
      h: 1,
      opacity: 1,
      visible: s.visible ?? true,
    }).doc;
  }
  return doc;
}

const vis = (d: LayerDoc) => Object.fromEntries(d.layers.map((l) => [l.id, l.visible]));

describe("显示顺序（栈顶在上）", () => {
  it("displayIdsOf：doc.layers 底→顶，显示为顶→底", () => {
    expect(displayIdsOf(docOf([{ id: "a" }, { id: "b" }, { id: "c" }]))).toEqual(["c", "b", "a"]);
  });

  it("空文档 → 空列表", () => {
    expect(displayIdsOf(emptyDoc(4, 4))).toEqual([]);
  });
});

describe("指针 Y → 行号 / 插入缝", () => {
  const H = 40;
  it("rowIndexAtY：整除落在行内，越界按首尾收", () => {
    expect(rowIndexAtY(0, H, 3)).toBe(0);
    expect(rowIndexAtY(39, H, 3)).toBe(0);
    expect(rowIndexAtY(40, H, 3)).toBe(1);
    expect(rowIndexAtY(119, H, 3)).toBe(2);
    expect(rowIndexAtY(500, H, 3)).toBe(2);
    expect(rowIndexAtY(-30, H, 3)).toBe(0);
  });

  it("slotAtY：离哪条缝近就落哪条（行中线是分界），0..count", () => {
    expect(slotAtY(0, H, 3)).toBe(0);
    expect(slotAtY(19, H, 3)).toBe(0);
    expect(slotAtY(21, H, 3)).toBe(1);
    expect(slotAtY(60, H, 3)).toBe(2); // 行 1 的下半 → 缝 2
    expect(slotAtY(119, H, 3)).toBe(3);
    expect(slotAtY(900, H, 3)).toBe(3);
    expect(slotAtY(-5, H, 3)).toBe(0);
  });

  it("rowsBetween：两个行号之间（含两端）按升序给出，方向无关", () => {
    expect(rowsBetween(1, 3)).toEqual([1, 2, 3]);
    expect(rowsBetween(3, 1)).toEqual([1, 2, 3]);
    expect(rowsBetween(2, 2)).toEqual([2]);
  });
});

describe("插入缝 → doc.layers 目标下标", () => {
  // 4 层，数组 [a,b,c,d]（底→顶），显示 [d,c,b,a]；缝 k 在显示行 k 之前
  it("拖栈顶 d 到最底（缝 4）→ 数组下标 0", () => {
    expect(targetIndexOfSlot(4, 4, 3)).toBe(0);
  });

  it("拖栈底 a 到最顶（缝 0）→ 数组下标 3", () => {
    expect(targetIndexOfSlot(0, 4, 0)).toBe(3);
  });

  it("拖 a（显示行 3）到 b 与 c 之间（缝 2）→ 数组 [b,a,c,d] 即下标 1", () => {
    expect(targetIndexOfSlot(2, 4, 0)).toBe(1);
  });

  it("拖 d（显示行 0）到 c 与 b 之间（缝 2）→ 数组 [a,b,d,c]... 即下标 2", () => {
    // 显示 [d,c,b,a] 去掉 d 插到缝 2（原编号）：[c,d,b,a] → 数组 [a,b,d,c]，d 在下标 2
    expect(targetIndexOfSlot(2, 4, 3)).toBe(2);
  });

  it("缝落在自己上下沿 = 没动：目标下标等于原下标", () => {
    // c 在数组下标 2，显示行 1：缝 1（上沿）与缝 2（下沿）都不动
    expect(targetIndexOfSlot(1, 4, 2)).toBe(2);
    expect(targetIndexOfSlot(2, 4, 2)).toBe(2);
  });
});

describe("眼睛批量设置", () => {
  it("setLayersVisible：只改指定层；全部本就一致 → 原样返回同一个 doc", () => {
    const doc = docOf([{ id: "a" }, { id: "b", visible: false }, { id: "c" }]);
    const next = setLayersVisible(doc, ["a", "b"], false);
    expect(vis(next)).toEqual({ a: false, b: false, c: true });
    expect(setLayersVisible(doc, ["b"], false)).toBe(doc);
    expect(setLayersVisible(doc, [], true)).toBe(doc);
    expect(setLayersVisible(doc, ["nope"], true)).toBe(doc);
  });
});

describe("独显 / 恢复独显", () => {
  it("首次：只留这一层可见（隐藏的这层也被打开），记下独显前状态", () => {
    const doc = docOf([{ id: "a" }, { id: "b", visible: false }, { id: "c" }]);
    const r = toggleSolo(doc, "b", null);
    expect(vis(r.doc)).toEqual({ a: false, b: true, c: false });
    expect(r.memo).not.toBeNull();
  });

  it("同一层再来一次（期间没人动显隐）→ 恢复独显之前各层状态，备忘清空", () => {
    const doc = docOf([{ id: "a" }, { id: "b", visible: false }, { id: "c" }]);
    const first = toggleSolo(doc, "b", null);
    const second = toggleSolo(first.doc, "b", first.memo);
    expect(vis(second.doc)).toEqual({ a: true, b: false, c: true });
    expect(second.memo).toBeNull();
  });

  it("独显期间手动改过任何层的显隐 → 不恢复，重新对这一层做独显", () => {
    const doc = docOf([{ id: "a" }, { id: "b" }, { id: "c" }]);
    const first = toggleSolo(doc, "b", null);
    const tampered = updateLayer(first.doc, "c", { visible: true });
    const again = toggleSolo(tampered, "b", first.memo);
    expect(vis(again.doc)).toEqual({ a: false, b: true, c: false });
    // 新的备忘记的是「手动改过之后」的状态，下次恢复回到那里
    const back = toggleSolo(again.doc, "b", again.memo);
    expect(vis(back.doc)).toEqual({ a: false, b: true, c: true });
  });

  it("换一个层独显：不恢复，对新层独显", () => {
    const doc = docOf([{ id: "a" }, { id: "b" }, { id: "c" }]);
    const first = toggleSolo(doc, "b", null);
    const other = toggleSolo(first.doc, "c", first.memo);
    expect(vis(other.doc)).toEqual({ a: false, b: false, c: true });
  });

  it("本来就只有这一层可见：独显没有任何变化，不留备忘（不让下一次 Alt+点 白恢复）", () => {
    const doc = docOf([{ id: "a", visible: false }, { id: "b" }]);
    const r = toggleSolo(doc, "b", null);
    expect(r.doc).toBe(doc);
    expect(r.memo).toBeNull();
  });

  it("独显期间新增的层不参与「是否被手动改过」的比较，恢复时它保持原样", () => {
    const doc = docOf([{ id: "a" }, { id: "b" }]);
    const first = toggleSolo(doc, "b", null);
    const withNew = addLayer(first.doc, {
      id: "n",
      name: "n",
      url: "",
      srcW: 1,
      srcH: 1,
      x: 0,
      y: 0,
      w: 1,
      h: 1,
      opacity: 1,
      visible: true,
    }).doc;
    const back = toggleSolo(withNew, "b", first.memo);
    expect(vis(back.doc)).toEqual({ a: true, b: true, n: true });
  });
});
