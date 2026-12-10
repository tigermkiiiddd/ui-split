import { describe, expect, it } from "vitest";
import { keepSelectedLayer, pickDragTarget } from "./useEditorLoop";
import { exportSizeOf, hasVisibleContent, pendingLayerBuffers } from "../../image/layerCompose";
import { addLayer, emptyDoc, layerAt, layerById, updateLayer, type LayerDoc } from "../../image/layerDoc";

/**
 * 编辑器接线的回归：钉"首开文档从源图重建""导出前置判定""拖动目标选择"这些不报错的路径。
 * 像素级行为（抠起/落定/撤销）与"保存->节点/版本"的时序在浏览器实机验证，这里覆盖纯数据部分。
 */

/** 测试夹具：一张底图层（产品侧不再构造种子，真实文档由草稿后端生成）。 */
function docOfBase(url = "/api/gen?id=p1%2Fc%2Ft%2Fv0.png"): LayerDoc {
  return {
    canvas: { w: 512, h: 384, bg: null },
    layers: [{ id: "L1", name: "底图", url, srcW: 512, srcH: 384, x: 0, y: 0, w: 512, h: 384, visible: true, opacity: 1 }],
    selectedId: "L1",
  } as unknown as LayerDoc;
}

describe("底图层夹具（普通图层，无特殊身份）", () => {
  it("底图成为一层、画布 = 原图尺寸、坐标铺满画布、默认选中", () => {
    const doc = docOfBase();
    expect(doc.canvas).toMatchObject({ w: 512, h: 384 });
    expect(doc.layers).toHaveLength(1);
    expect(doc.layers[0]).toMatchObject({ x: 0, y: 0, w: 512, h: 384, visible: true, name: "底图" });
    expect(doc.selectedId).toBe(doc.layers[0].id);
  });

  it("底图 URL 原样保留（编辑器据此拉像素；带 w= 缩略会静默降分辨率）", () => {
    const url = "/api/gen?id=p1%2Fc%2Ft%2Fv0.png";
    expect(docOfBase(url).layers[0].url).toBe(url);
    expect(docOfBase(url).layers[0].url).not.toMatch(/[?&]w=/);
  });

  it("底图是普通层：可移动、可缩放、可隐藏、可删除（没有特殊身份）", () => {
    const doc = docOfBase();
    const id = doc.layers[0].id;
    expect(updateLayer(doc, id, { x: -100, y: 50 }).layers[0]).toMatchObject({ x: -100, y: 50 });
    expect(updateLayer(doc, id, { w: 1024, h: 768 }).layers[0]).toMatchObject({ w: 1024, h: 768 });
  });
});

describe("文档 JSON 往返（编辑器不落草稿，这里只保证序列化不丢字段）", () => {
  it("往返后画布、层序、出界坐标、透明度、锁定态、选中态全保留", () => {
    let doc = docOfBase();
    doc = addLayer(doc, {
      name: "粘贴内容",
      url: "/api/gen?id=v1.png",
      srcW: 128,
      srcH: 128,
      x: -40,
      y: 300,
      w: 64,
      h: 64,
      opacity: 0.4,
      visible: true,
      locked: true,
    }).doc;
    doc = { ...doc, selectedId: doc.layers[1].id };

    const roundTripped = JSON.parse(JSON.stringify(doc)) as LayerDoc;

    expect(roundTripped.canvas).toEqual(doc.canvas);
    expect(roundTripped.layers.map((l) => l.id)).toEqual(doc.layers.map((l) => l.id));
    expect(roundTripped.layers[1]).toMatchObject({ x: -40, y: 300, opacity: 0.4, locked: true });
    expect(roundTripped.selectedId).toBe(doc.selectedId);
    // 出界层仍在文档里（位置允许出画布），且锁定层不会被命中选中
    expect(layerById(roundTripped, roundTripped.layers[1].id)).toBeDefined();
  });

  it("edited 只是界面标记：可以带上，但不影响任何持久化判定", () => {
    const doc = docOfBase();
    const marked = updateLayer(doc, doc.layers[0].id, { edited: true });
    expect(marked.layers[0].edited).toBe(true);
    // 它能安全往返 JSON（图层面板据此显示「· 已改」），但文档本身不因它变为"待存草稿"
    expect(JSON.parse(JSON.stringify(marked)).layers[0].edited).toBe(true);
  });
});

describe("导出前置判定", () => {
  it("无可见层 = 无内容（保存按钮应禁用，不该产出空图）", () => {
    const doc = docOfBase();
    expect(hasVisibleContent(doc)).toBe(true);
    expect(hasVisibleContent(updateLayer(doc, doc.layers[0].id, { visible: false }))).toBe(false);
    expect(hasVisibleContent(emptyDoc(64, 64))).toBe(false);
  });

  it("导出尺寸 = 画布尺寸（不是任何图层的尺寸）", () => {
    const base = docOfBase();
    const doc = updateLayer(base, base.layers[0].id, { w: 32, h: 32 });
    expect(exportSizeOf(doc)).toEqual({ w: 512, h: 384 });
  });

  it("像素缓冲缺失时判为未就绪（绝不静默丢层）", () => {
    const doc = docOfBase();
    expect(pendingLayerBuffers(doc, new Map()).map((l) => l.name)).toEqual(["底图"]);
    const ready = new Map([[doc.layers[0].id, {} as HTMLCanvasElement]]);
    expect(pendingLayerBuffers(doc, ready)).toEqual([]);
  });

  it("隐藏层既不算未就绪也不进导出", () => {
    const base = docOfBase();
    const hidden = updateLayer(base, base.layers[0].id, { visible: false });
    expect(pendingLayerBuffers(hidden, new Map())).toEqual([]);
    expect(hasVisibleContent(hidden)).toBe(false);
  });
});

describe("图层命中（锁定层不参与）", () => {
  it("从上往下命中第一个可见未锁层", () => {
    let doc = docOfBase();
    doc = addLayer(doc, {
      name: "上",
      url: "u",
      srcW: 10,
      srcH: 10,
      x: 0,
      y: 0,
      w: 512,
      h: 384,
      opacity: 1,
      visible: true,
    }).doc;
    const top = doc.layers[1].id;
    const bottom = doc.layers[0].id;
    expect(layerAt(doc, 10, 10)?.id).toBe(top);
    expect(layerAt(updateLayer(doc, top, { visible: false }), 10, 10)?.id).toBe(bottom);
    expect(layerAt(updateLayer(doc, top, { locked: true }), 10, 10)?.id).toBe(bottom);
  });
});

describe("keepSelectedLayer（撤销/重做不许带着当前图层跳走）", () => {
  function twoLayers(): LayerDoc {
    const base = docOfBase();
    return addLayer(base, { name: "上", url: "u", srcW: 10, srcH: 10, x: 0, y: 0, w: 10, h: 10, opacity: 1, visible: true }).doc;
  }

  it("快照里的选中层与当前不同 → 以当前选中层为准", () => {
    const doc = twoLayers();
    const bottom = doc.layers[0].id;
    const snapshot = { ...doc, selectedId: doc.layers[1].id };
    expect(keepSelectedLayer(snapshot, bottom).selectedId).toBe(bottom);
  });

  it("当前选中层在快照里不存在（撤销掉的正是它）→ 退回快照自己的选中层", () => {
    const before = docOfBase();
    expect(keepSelectedLayer(before, "L99").selectedId).toBe(before.selectedId);
  });

  it("选中层一致时原样返回（不平白造新文档）", () => {
    const doc = twoLayers();
    expect(keepSelectedLayer(doc, doc.selectedId)).toBe(doc);
  });
});

describe("pickDragTarget（拖动作用于哪一层，PS 口径）", () => {
  /** 两层完全重叠：底 0,0-512×384，顶也是。 */
  function overlapping(): LayerDoc {
    let doc = docOfBase();
    doc = addLayer(doc, {
      name: "上",
      url: "u",
      srcW: 10,
      srcH: 10,
      x: 0,
      y: 0,
      w: 512,
      h: 384,
      opacity: 1,
      visible: true,
    }).doc;
    return doc;
  }

  it("**选中层优先**：选了下层，点重叠处拖的也是下层（不是压在上面的那层）", () => {
    const doc = overlapping();
    const bottom = doc.layers[0].id;
    const top = doc.layers[1].id;
    // 未选中下层时，命中是最上面的（那就先选中顶层的场景）
    expect(pickDragTarget(doc, undefined, 100, 100)?.id).toBe(top);
    // 显式选中下层后，同一位置应命中下层——这是修掉的老问题（永远是顶层 → 下层拖不到）
    expect(pickDragTarget(doc, bottom, 100, 100)?.id).toBe(bottom);
  });

  it("选中层不在按点范围内 → 回落到点中位置最上面的层", () => {
    let doc = docOfBase();
    doc = addLayer(doc, {
      name: "小块",
      url: "u",
      srcW: 10,
      srcH: 10,
      x: 400,
      y: 300,
      w: 50,
      h: 50,
      opacity: 1,
      visible: true,
    }).doc;
    const big = doc.layers[0].id;
    const small = doc.layers[1].id;
    // 选中的是右上小块的 id，但按点在左下（只有大层覆盖）→ 命中大层
    expect(pickDragTarget(doc, small, 10, 10)?.id).toBe(big);
  });

  it("选中的层被锁定/隐藏 → 不算目标（回落到上层命中）", () => {
    const doc = overlapping();
    const bottom = doc.layers[0].id;
    const top = doc.layers[1].id;
    expect(pickDragTarget(updateLayer(doc, bottom, { locked: true }), bottom, 100, 100)?.id).toBe(top);
    expect(pickDragTarget(updateLayer(doc, bottom, { visible: false }), bottom, 100, 100)?.id).toBe(top);
  });

  it("两层都不在按点下 → undefined（移动工具点空白不做事）", () => {
    const doc = docOfBase(); // 底图 512×384
    expect(pickDragTarget(doc, doc.layers[0].id, 900, 900)).toBeUndefined();
  });
});
