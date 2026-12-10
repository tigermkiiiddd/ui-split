// @vitest-environment happy-dom
import { act, createElement } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { emptyDoc, type LayerDoc } from "../../image/layerDoc";
import { syncedCanvasDoc } from "./agentCanvasSize";
import { useEditorLoop, type EditorLoop } from "./useEditorLoop";

/**
 * 后端画布尺寸回灌（screens SSE 重取）不得进撤销栈。
 * 症状（真浏览器复现）：无图界面拖 MOSS 框、存版面后，回灌把同尺寸画布记成「图层结构」，
 * 第一次 Ctrl+Z 撤的是它，框没回去。回灌只能经 applyDoc 直写，尺寸没变整段不动。
 */

let container: HTMLDivElement;
let root: Root;

beforeEach(() => {
  container = document.createElement("div");
  document.body.appendChild(container);
  root = createRoot(container);
});

afterEach(() => {
  act(() => root.unmount());
  container.remove();
});

/** 挂一个 useEditorLoop；返回的 h.loop 每次读都是最新渲染的那份。 */
function mountLoop(initial: LayerDoc) {
  const h = {} as { loop: EditorLoop };
  function Probe() {
    h.loop = useEditorLoop(initial);
    return null;
  }
  act(() => root.render(createElement(Probe)));
  return h;
}

describe("syncedCanvasDoc", () => {
  it("尺寸没变返回 null", () => {
    expect(syncedCanvasDoc(emptyDoc(720, 1280), { w: 720, h: 1280 }, [])).toBeNull();
  });

  it("尺寸变了：画布改成后端尺寸，参考线按居中锚点平移", () => {
    const out = syncedCanvasDoc(emptyDoc(720, 1280), { w: 1000, h: 500 }, [{ id: "g1", axis: "v", pos: 360 }]);
    expect(out?.doc.canvas).toMatchObject({ w: 1000, h: 500 });
    // 居中锚点：宽 720→1000，dx = 140，竖线 360 → 500
    expect(out?.guides).toEqual([{ id: "g1", axis: "v", pos: 500 }]);
  });
});

describe("后端回灌不进撤销栈", () => {
  it("同尺寸回灌：文档引用不变、无撤销条目", () => {
    const h = mountLoop(emptyDoc(720, 1280));
    const before = h.loop.docNow();
    const synced = syncedCanvasDoc(before, { w: 720, h: 1280 }, []);
    if (synced) act(() => h.loop.applyDoc(() => synced.doc));
    expect(h.loop.docNow()).toBe(before);
    expect(h.loop.canUndo).toBe(false);
  });

  it("不同尺寸回灌：文档更新，仍无撤销条目", () => {
    const h = mountLoop(emptyDoc(720, 1280));
    const synced = syncedCanvasDoc(h.loop.docNow(), { w: 1000, h: 500 }, []);
    act(() => h.loop.applyDoc(() => synced!.doc));
    expect(h.loop.docNow().canvas).toMatchObject({ w: 1000, h: 500 });
    expect(h.loop.canUndo).toBe(false);
  });

  it("用户操作之后回灌：撤销撤的仍是用户操作，不是回灌", () => {
    const h = mountLoop(emptyDoc(720, 1280));
    act(() => h.loop.commitStructural({ doc: { ...h.loop.docNow(), canvas: { ...h.loop.docNow().canvas, bg: "#ffffff" } } }));
    expect(h.loop.canUndo).toBe(true);
    const synced = syncedCanvasDoc(h.loop.docNow(), { w: 1000, h: 500 }, []);
    act(() => h.loop.applyDoc(() => synced!.doc));
    act(() => h.loop.undo());
    expect(h.loop.docNow().canvas.bg).toBeNull();
    expect(h.loop.canUndo).toBe(false);
  });
});
