import { describe, expect, it } from "vitest";
import {
  addLayer,
  duplicateLayer,
  editableIssueOf,
  emptyDoc,
  fitRectIntoCanvas,
  layerAt,
  layerFromPaste,
  lockedRefusal,
  maskApplies,
  maskRefusal,
  mergeDownPlanOf,
  moveLayerOrder,
  moveLayerToIndex,
  newCurveLayer,
  newLayerId,
  removeLayer,
  overlayViewFlags,
  toggleMaskEnabled,
  transformableLayer,
  updateLayer,
  viewPatchOf,
  type EditorLayer,
  type LayerDoc,
} from "./layerDoc";

describe("像素编辑准入判定 editableIssueOf（单源：两种原因分开）", () => {
  it("选中的层存在且可见 → 可编辑（null）", () => {
    const doc = { ...docWith([{ id: "A" }]), selectedId: "A" };
    expect(editableIssueOf(doc)).toBeNull();
  });

  it("没有选中层（selectedId 空 / 指向不存在的层）→ no-selection", () => {
    expect(editableIssueOf({ ...docWith([{ id: "A" }]), selectedId: undefined })).toBe("no-selection");
    expect(editableIssueOf({ ...docWith([{ id: "A" }]), selectedId: "ghost" })).toBe("no-selection");
  });

  it("选中的层隐藏 → hidden（即使没锁定）", () => {
    const doc = { ...docWith([{ id: "A", visible: false }]), selectedId: "A" };
    expect(editableIssueOf(doc)).toBe("hidden");
  });

  it("选中的层锁定 → 仍可编辑（锁定只禁移动/删除，内容照常可改）", () => {
    const doc = { ...docWith([{ id: "A", locked: true }]), selectedId: "A" };
    expect(editableIssueOf(doc)).toBeNull();
  });
});

describe("锁定语义（用户定稿：锁定不能删、不能移动，但可以编辑）", () => {
  it("lockedRefusal：未锁定 → null；锁定 → 带动作动词的拒绝文案", () => {
    const free = { ...layerOfTest(), locked: false };
    const locked = { ...layerOfTest(), name: "底图", locked: true };
    expect(lockedRefusal(free, "delete")).toBeNull();
    expect(lockedRefusal(locked, "delete")).toBe("「底图」已锁定，先解锁再删除");
    expect(lockedRefusal(locked, "merge")).toBe("「底图」已锁定，先解锁再合并");
  });

  it("transformableLayer：锁定层不给整层变换（移动/缩放/斜切的准入）", () => {
    const layer = layerOfTest();
    expect(transformableLayer(layer)).toBe(layer);
    expect(transformableLayer({ ...layer, locked: true })).toBeNull();
    expect(transformableLayer(undefined)).toBeNull();
    expect(transformableLayer(null)).toBeNull();
  });
});

describe("蒙版准入 maskRefusal（单源：菜单与编辑器共用）", () => {
  it("像素层（含缺省 kind）与智能层可挂蒙版 → null", () => {
    expect(maskRefusal(layerOfTest())).toBeNull();
    expect(maskRefusal({ ...layerOfTest(), kind: "pixel" })).toBeNull();
    expect(maskRefusal({ ...layerOfTest(), kind: "smart" })).toBeNull();
  });

  it("曲线层：没有像素可挂，给出原因", () => {
    expect(maskRefusal({ ...layerOfTest(), kind: "curve" })).toBe("曲线层是调整参数，没有像素可挂蒙版");
  });

  it("文字层：位图尺寸会随重排变，要求先栅格化", () => {
    const reason = maskRefusal({ ...layerOfTest(), kind: "text" });
    expect(reason).toContain("栅格化");
  });
});

function layerOfTest(): EditorLayer {
  return { id: "A", name: "层", url: "u", srcW: 10, srcH: 10, x: 0, y: 0, w: 10, h: 10, opacity: 1, visible: true };
}

function docWith(layers: Partial<EditorLayer>[], w = 100, h = 100): LayerDoc {
  let doc = emptyDoc(w, h);
  for (const l of layers) {
    doc = addLayer(doc, {
      name: l.name ?? "层",
      url: l.url ?? "u",
      srcW: l.srcW ?? 100,
      srcH: l.srcH ?? 100,
      x: l.x ?? 0,
      y: l.y ?? 0,
      w: l.w ?? 50,
      h: l.h ?? 50,
      opacity: l.opacity ?? 1,
      visible: l.visible ?? true,
      locked: l.locked,
      id: l.id,
    }).doc;
  }
  return doc;
}

describe("layerDoc 基本操作", () => {
  it("newLayerId 不与已有 id 撞，且第一个是 L1", () => {
    expect(newLayerId([])).toBe("L1");
    expect(newLayerId([{ id: "L1" } as EditorLayer])).toBe("L2");
  });

  it("addLayer 放栈顶并自动选中", () => {
    const doc = docWith([{ name: "底" }, { name: "上" }]);
    expect(doc.layers.map((l) => l.name)).toEqual(["底", "上"]);
    expect(doc.selectedId).toBe(doc.layers[1].id);
  });

  it("updateLayer 只改目标层（浅合并）", () => {
    const doc = docWith([{ id: "a", name: "A", x: 5 }, { id: "b", name: "B" }]);
    const next = updateLayer(doc, "a", { x: 42, opacity: 0.3 });
    expect(next.layers[0]).toMatchObject({ id: "a", name: "A", x: 42, opacity: 0.3 });
    expect(next.layers[1]).toMatchObject({ id: "b", name: "B", x: 0 });
  });

  it("updateLayer 没改东西（patch 与现值全等）→ 原样返回同一引用", () => {
    const doc = docWith([{ id: "a", name: "A", x: 5 }, { id: "b", name: "B" }]);
    expect(updateLayer(doc, "a", { x: 5, name: "A" })).toBe(doc);
  });

  it("updateLayer id 不存在 → 原样返回同一引用", () => {
    const doc = docWith([{ id: "a" }]);
    expect(updateLayer(doc, "nope", { x: 1 })).toBe(doc);
  });

  it("updateLayer 有字段真改了 → 新文档，目标层已改，其它层保持原引用", () => {
    const doc = docWith([{ id: "a", x: 5 }, { id: "b", name: "B" }]);
    const next = updateLayer(doc, "a", { x: 6 });
    expect(next).not.toBe(doc);
    expect(next.layers[0]).toMatchObject({ id: "a", x: 6 });
    expect(next.layers[1]).toBe(doc.layers[1]);
  });

  it("updateLayer 空 patch → 原样返回同一引用", () => {
    const doc = docWith([{ id: "a" }]);
    expect(updateLayer(doc, "a", {})).toBe(doc);
  });

  it("removeLayer 删层并清掉选中（删其它层时选中保留）", () => {
    const doc = docWith([{ id: "a" }, { id: "b" }]);
    expect(removeLayer(doc, "b").selectedId).toBe(doc.selectedId === "b" ? undefined : doc.selectedId);
    expect(removeLayer(doc, "b").layers.map((l) => l.id)).toEqual(["a"]);
    const sel = { ...doc, selectedId: "a" };
    expect(removeLayer(sel, "b").selectedId).toBe("a");
  });

  it("duplicateLayer 副本贴在原层上方并偏移", () => {
    const doc = docWith([{ id: "a", name: "底", x: 0 }, { id: "b", name: "上", x: 10 }]);
    const next = duplicateLayer(doc, "a", 8);
    expect(next.layers.map((l) => l.name)).toEqual(["底", "底 副本", "上"]);
    expect(next.layers[1]).toMatchObject({ x: 8 });
    expect(next.selectedId).toBe(next.layers[1].id);
  });

  it("duplicateLayer 不复制拆 UI 角色标记 role（「原图」只能有一个）与锁定态", () => {
    let doc = docWith([{ id: "orig", name: "原图", locked: true }]);
    doc = updateLayer(doc, "orig", { role: "split-original" });
    const next = duplicateLayer(doc, "orig", 8);
    const copy = next.layers[1];
    expect(copy.role).toBeUndefined();
    expect(copy.locked).toBeUndefined();
    expect("role" in copy).toBe(false);
    // 原层不受影响（角色与锁定都还在原层上）
    expect(next.layers[0]).toMatchObject({ role: "split-original", locked: true });
  });


  it("moveLayerOrder 到边界原样返回", () => {
    const doc = docWith([{ id: "a" }, { id: "b" }]);
    expect(moveLayerOrder(doc, "a", -1)).toBe(doc);
    expect(moveLayerOrder(doc, "b", 1)).toBe(doc);
    expect(moveLayerOrder(doc, "a", 1).layers.map((l) => l.id)).toEqual(["b", "a"]);
  });

  describe("moveLayerToIndex（拖动排序：一次到位）", () => {
    const ids = (d: LayerDoc) => d.layers.map((l) => l.id);

    it("从底挪到顶、从顶挪到底，其余相对顺序不变", () => {
      const doc = docWith([{ id: "a" }, { id: "b" }, { id: "c" }, { id: "d" }]);
      expect(ids(moveLayerToIndex(doc, "a", 3))).toEqual(["b", "c", "d", "a"]);
      expect(ids(moveLayerToIndex(doc, "d", 0))).toEqual(["d", "a", "b", "c"]);
    });

    it("挪到中间位置", () => {
      const doc = docWith([{ id: "a" }, { id: "b" }, { id: "c" }, { id: "d" }]);
      expect(ids(moveLayerToIndex(doc, "a", 2))).toEqual(["b", "c", "a", "d"]);
      expect(ids(moveLayerToIndex(doc, "c", 1))).toEqual(["a", "c", "b", "d"]);
    });

    it("位置没变 / id 不存在 → 原样返回同一个 doc", () => {
      const doc = docWith([{ id: "a" }, { id: "b" }]);
      expect(moveLayerToIndex(doc, "a", 0)).toBe(doc);
      expect(moveLayerToIndex(doc, "nope", 1)).toBe(doc);
    });

    it("下标越界按边界收；选中态与图层内容不丢", () => {
      const doc = docWith([{ id: "a" }, { id: "b" }, { id: "c" }]);
      const up = moveLayerToIndex(doc, "a", 99);
      expect(ids(up)).toEqual(["b", "c", "a"]);
      expect(up.selectedId).toBe(doc.selectedId);
      expect(up.layers[2]).toBe(doc.layers[0]);
      expect(ids(moveLayerToIndex(doc, "c", -5))).toEqual(["c", "a", "b"]);
    });
  });

  it("layerAt 从上往下命中，跳过隐藏层与锁定层", () => {
    const doc = docWith([
      { id: "bottom", x: 0, y: 0, w: 100, h: 100 },
      { id: "top", x: 0, y: 0, w: 100, h: 100 },
    ]);
    expect(layerAt(doc, 10, 10)?.id).toBe("top");
    expect(layerAt(doc, 200, 200)).toBeUndefined();
    // 顶层隐藏 → 命中下层
    expect(layerAt(updateLayer(doc, "top", { visible: false }), 10, 10)?.id).toBe("bottom");
    // 顶层锁定 → 命中下层（锁定层不可选，防误动底图）
    expect(layerAt(updateLayer(doc, "top", { locked: true }), 10, 10)?.id).toBe("bottom");
  });
});

describe("画布/图层关系", () => {
  it("fitRectIntoCanvas 等比装入并居中；只缩不放", () => {
    const canvas = { w: 100, h: 100, bg: null };
    expect(fitRectIntoCanvas(200, 100, canvas)).toEqual({ x: 0, y: 25, w: 100, h: 50 });
    // 小图按原尺寸放入（不放大到铺满——放大是显式操作）
    expect(fitRectIntoCanvas(50, 50, canvas)).toEqual({ x: 25, y: 25, w: 50, h: 50 });
    expect(fitRectIntoCanvas(10, 40, canvas)).toEqual({ x: 45, y: 30, w: 10, h: 40 });
  });

  it("layerFromPaste 居中等比放入且可选", () => {
    const doc = emptyDoc(100, 50);
    const { doc: next, layer } = layerFromPaste(doc, "/api/gen?id=x", "粘贴图", 200, 200);
    expect(layer).toMatchObject({ x: 25, y: 0, w: 50, h: 50 });
    expect(next.selectedId).toBe(layer.id);
  });

  it("图层位置允许出画布（不钳制）", () => {
    const doc = docWith([{ id: "a", x: -30, y: -10, w: 50, h: 50 }], 100, 100);
    expect(doc.layers[0]).toMatchObject({ x: -30, y: -10 });
  });

  it("emptyDoc 夹取非法画布尺寸", () => {
    expect(emptyDoc(0, -5).canvas).toMatchObject({ w: 1, h: 1 });
    expect(emptyDoc(999999, 100).canvas.w).toBe(8192);
  });
});

describe("蒙版显影开关", () => {
  it("maskApplies：挂了蒙版且没停用才参与显影", () => {
    expect(maskApplies({})).toBe(false);
    expect(maskApplies({ hasMask: true })).toBe(true);
    expect(maskApplies({ hasMask: true, maskDisabled: false })).toBe(true);
    expect(maskApplies({ hasMask: true, maskDisabled: true })).toBe(false);
    expect(maskApplies({ hasMask: false, maskDisabled: false })).toBe(false);
  });

  it("toggleMaskEnabled：停用 ↔ 启用来回切，蒙版数据（hasMask / maskUrl）不动", () => {
    const base = docWith([{ id: "a" }]);
    const doc = updateLayer(base, "a", { hasMask: true, maskUrl: "m" });
    const off = toggleMaskEnabled(doc, "a");
    expect(off.layers[0]).toMatchObject({ hasMask: true, maskUrl: "m", maskDisabled: true });
    const on = toggleMaskEnabled(off, "a");
    expect(on.layers[0]).toMatchObject({ hasMask: true, maskUrl: "m", maskDisabled: false });
    expect(maskApplies(on.layers[0])).toBe(true);
  });

  it("toggleMaskEnabled：没挂蒙版的层 / 不存在的层 = 原样返回同一个 doc（不产生空撤销）", () => {
    const doc = docWith([{ id: "a" }]);
    expect(toggleMaskEnabled(doc, "a")).toBe(doc);
    expect(toggleMaskEnabled(doc, "nope")).toBe(doc);
  });
});

describe("曲线调整图层", () => {
  it("newCurveLayer：栈顶、kind=curve、恒等曲线、覆盖全画布", () => {
    const doc = emptyDoc(200, 120);
    const { doc: after, id } = newCurveLayer(doc);
    const layer = after.layers.find((l) => l.id === id);
    expect(layer).toMatchObject({ kind: "curve", x: 0, y: 0, w: 200, h: 120 });
    expect(layer?.curvePoints).toEqual([
      { x: 0, y: 0 },
      { x: 1, y: 1 },
    ]);
    expect(after.selectedId).toBe(id);
  });

  it("mergeDownPlanOf：曲线层不参与向下合并（参数层没有像素可烙）", () => {
    let doc = emptyDoc(100, 100);
    doc = addLayer(doc, { name: "底", url: "u1", srcW: 10, srcH: 10, x: 0, y: 0, w: 10, h: 10, opacity: 1, visible: true }).doc;
    const curve = newCurveLayer(doc);
    expect(mergeDownPlanOf(curve.doc)).toBeNull();
    // 下层是曲线层也不合（上层像素会跳过中间的调整层，语义错）
    const pixelOnCurve = newCurveLayer(curve.doc);
    const { doc: withPixel } = addLayer(pixelOnCurve.doc, {
      name: "顶", url: "u2", srcW: 10, srcH: 10, x: 0, y: 0, w: 10, h: 10, opacity: 1, visible: true,
    });
    expect(mergeDownPlanOf(withPixel)).toBeNull();
  });

  it("layerAt 命中测试跳过曲线层（它没有像素，点它不该选中挡版）", () => {
    let doc = emptyDoc(100, 100);
    doc = addLayer(doc, { name: "底", url: "u1", srcW: 100, srcH: 100, x: 0, y: 0, w: 100, h: 100, opacity: 1, visible: true }).doc;
    const { doc: withCurve } = newCurveLayer(doc);
    expect(layerAt(withCurve, 50, 50)?.kind ?? "pixel").toBe("pixel");
  });
});

describe("视图标记（无损操作）：overlayViewFlags 与 viewPatchOf（镜像 LayerDocOps.OverlayViewFlags）", () => {
  const base = (over: Partial<EditorLayer> = {}): EditorLayer =>
    ({ id: "L1", name: "底", url: "u", x: 0, y: 0, w: 10, h: 10, srcW: 10, srcH: 10, opacity: 1, visible: true, ...over }) as EditorLayer;
  const docOf = (layers: EditorLayer[]): LayerDoc => ({ canvas: { w: 10, h: 10, bg: null }, layers, selectedId: layers[0]?.id }) as LayerDoc;

  it("这一步没动的标记取当前文档；结构（名字、透明度）保留目标自己的", () => {
    const target = docOf([base({ visible: true, name: "旧名", opacity: 0.4 })]);
    const current = docOf([base({ visible: false, locked: true, maskDisabled: true, name: "新名", opacity: 1 })]);
    // 步的前后快照里显隐 / 锁定 / 蒙版都没变
    const step = docOf([base({ visible: true, name: "旧名", opacity: 0.4 })]);

    const out = overlayViewFlags(target, current, step, step);

    expect(out.layers[0]).toMatchObject({ visible: false, locked: true, maskDisabled: true, name: "旧名", opacity: 0.4 });
  });

  it("撤销笔刷步：步内没改显隐，当前隐藏着 → 撤销后仍隐藏", () => {
    const stepBefore = docOf([base({ visible: true })]);
    const stepAfter = docOf([base({ visible: true })]);
    const current = docOf([base({ visible: false })]);

    expect(overlayViewFlags(stepBefore, current, stepBefore, stepAfter).layers[0].visible).toBe(false);
  });

  it("撤销 AI 编辑步：这一步把蒙版显影停用了（缺省 → true），撤销后重新显影（取目标的缺省）", () => {
    const stepBefore = docOf([base({ id: "L1" })]);
    const stepAfter = docOf([base({ id: "L1", maskDisabled: true })]);
    const current = stepAfter;

    expect(overlayViewFlags(stepBefore, current, stepBefore, stepAfter).layers[0].maskDisabled).toBeUndefined();
  });

  it("撤销开工步：这一步把底图锁上了，撤销后解锁；这一步没动的显隐仍取当前", () => {
    const stepBefore = docOf([base({ id: "L1", visible: true })]);
    const stepAfter = docOf([base({ id: "L1", visible: true, locked: true })]);
    const current = docOf([base({ id: "L1", visible: false, locked: true })]);

    const out = overlayViewFlags(stepBefore, current, stepBefore, stepAfter).layers[0];
    expect(out.locked).toBeUndefined();
    expect(out.visible).toBe(false);
  });

  it("重做：目标是步的 after，这一步改过的标记取 after 的值", () => {
    const stepBefore = docOf([base({ id: "L1", locked: undefined })]);
    const stepAfter = docOf([base({ id: "L1", locked: true })]);
    const current = docOf([base({ id: "L1", locked: undefined })]);

    expect(overlayViewFlags(stepAfter, current, stepBefore, stepAfter).layers[0].locked).toBe(true);
  });

  it("当前文档没有某标记（undefined）且这一步没动它 → 结果里也是 undefined（= 未锁），与后端删键口径一致", () => {
    const target = docOf([base({ locked: true })]);
    const current = docOf([base({ locked: undefined })]);
    const step = docOf([base({ locked: true })]);

    expect(overlayViewFlags(target, current, step, step).layers[0].locked).toBeUndefined();
  });

  it("只在目标里的层保留自己的标记；两边都无变化时原样返回同一个对象", () => {
    const target = docOf([base({ id: "L1", visible: true }), base({ id: "L9", visible: true, locked: true })]);
    const current = docOf([base({ id: "L1", visible: true })]);

    const out = overlayViewFlags(target, current, target, target);
    expect(out.layers[1]).toMatchObject({ id: "L9", visible: true, locked: true });
    expect(overlayViewFlags(target, target, target, target)).toBe(target);
  });

  it("viewPatchOf：只列出视图标记变了的层与键；未设的按 false 落进补丁", () => {
    const before = docOf([base({ id: "A" }), base({ id: "B", locked: true })]);
    const after = docOf([base({ id: "A", visible: false }), base({ id: "B", locked: undefined })]);

    expect(viewPatchOf(before, after)).toEqual({
      A: { visible: false },
      B: { locked: false },
    });
  });

  it("viewPatchOf：标记没变（只改了名字）→ 空补丁，不触发草稿写入", () => {
    const d = docOf([base({ id: "A", name: "x" })]);
    expect(viewPatchOf(d, { ...d, layers: [{ ...d.layers[0], name: "改名不算视图" }] })).toEqual({});
  });
});
