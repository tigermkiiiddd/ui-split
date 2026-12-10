import { describe, expect, it } from "vitest";
import { routePointerDown, type PointerRoute } from "./useEditorLoop";

/**
 * 工具分工的回归（这张表就是"两个工具的纪律"）。
 *
 * 为什么要专门测它：这两个工具的行为曾被改成"有选区时两个工具一个样"（都搬像素），
 * 用户一眼看出「你没有区分选择工具和移动工具」。散在 if 链里的工具分支没法测、只会被改坏，
 * 抽成纯函数之后这条纪律就钉住了。
 *
 * 分工（拆层工作台只保留三组工具，绘画族已随工作流收缩删除）：
 * - **框选 / 椭圆**只管选区：拖 = 拉新选区；在选区里拖 = 挪选区框（像素不动）。
 * - **移动**只管内容：有选区拖 = 搬那块像素；无选区拖 = 搬整层。
 * - **文字**不经过路由：画布点击由手势执行器直接落层，路由恒为 none。
 */

const sel = { x: 10, y: 10, w: 100, h: 80 };
const rectSel = { kind: "rect" as const, rect: sel };

function route(over: Partial<PointerRoute> = {}): PointerRoute {
  return {
    tool: "select",
    hasFloat: false,
    floatHit: null,
    selection: null,
    inSelection: false,
    hitLayerId: null,
    alt: false,
    shift: false,
    ...over,
  };
}

describe("框选（M）：只管选区", () => {
  it("无选区 → 拉新选区", () => {
    expect(routePointerDown(route())).toEqual({ kind: "newSelection" });
  });

  it("有选区、在选区里按下 → 挪选区框（绝不搬像素）", () => {
    const intent = routePointerDown(route({ selection: rectSel, inSelection: true }));
    expect(intent).toEqual({ kind: "moveSelection" });
  });

  it("有选区、在选区外按下 → 拉新选区（不能搬像素、不能拖整层）", () => {
    const intent = routePointerDown(
      route({ selection: rectSel, inSelection: false, hitLayerId: "L1" }),
    );
    expect(intent).toEqual({ kind: "newSelection" });
  });

  it("即使点在图层上、即使按了 Alt，框选工具也不搬像素", () => {
    const intent = routePointerDown(
      route({ selection: rectSel, inSelection: true, hitLayerId: "L1", alt: true }),
    );
    expect(intent).toEqual({ kind: "newSelection" });
  });

  it("按着 Shift 在选区里按下 = 加选，拉新框而不是挪框", () => {
    const intent = routePointerDown(route({ selection: rectSel, inSelection: true, shift: true }));
    expect(intent).toEqual({ kind: "newSelection" });
  });

  it("椭圆选框与矩形选框同一套路由：空白处拉新选区，选区里拖 = 挪框", () => {
    expect(routePointerDown(route({ tool: "ellipse" }))).toEqual({ kind: "newSelection" });
    expect(
      routePointerDown(route({ tool: "ellipse", selection: rectSel, inSelection: true })),
    ).toEqual({ kind: "moveSelection" });
  });
});

describe("移动（V）：只管内容", () => {
  it("有选区（不论按在选区里还是外）→ 搬那块像素", () => {
    expect(
      routePointerDown(route({ tool: "move", selection: rectSel, inSelection: true })),
    ).toEqual({ kind: "liftPixels", copy: false });
    expect(
      routePointerDown(route({ tool: "move", selection: rectSel, inSelection: false })),
    ).toEqual({ kind: "liftPixels", copy: false });
  });

  it("Alt + 拖 = 复制那块像素（保留源）", () => {
    const intent = routePointerDown(route({ tool: "move", selection: rectSel, alt: true }));
    expect(intent).toEqual({ kind: "liftPixels", copy: true });
  });

  it("无选区、点在图层上 → 搬整层", () => {
    const intent = routePointerDown(route({ tool: "move", hitLayerId: "L1" }));
    expect(intent).toEqual({ kind: "layerMove", layerId: "L1" });
  });

  it("无选区、没点中图层 → 什么都不做（拉选区是框选工具的活）", () => {
    expect(routePointerDown(route({ tool: "move" }))).toEqual({ kind: "none" });
  });

  it("移动工具绝不改选区形状（不会拉新框、不会挪框）", () => {
    for (const inSelection of [true, false]) {
      const intent = routePointerDown(
        route({ tool: "move", selection: rectSel, inSelection, hitLayerId: "L1" }),
      );
      expect(intent.kind).toBe("liftPixels");
    }
  });
});

describe("两个工具互不越界（一句话版本）", () => {
  it("框选从不搬内容；移动从不改选区框", () => {
    const selectInSel = routePointerDown(route({ selection: rectSel, inSelection: true }));
    const moveInSel = routePointerDown(
      route({ tool: "move", selection: rectSel, inSelection: true }),
    );
    expect(selectInSel.kind).not.toBe("liftPixels");
    expect(moveInSel.kind).not.toBe("newSelection");
    expect(moveInSel.kind).not.toBe("moveSelection");
  });
});

describe("浮动块优先（不看工具）", () => {
  it("浮动块手柄命中 → 缩放这块像素", () => {
    const intent = routePointerDown(route({ hasFloat: true, floatHit: "nw" }));
    expect(intent).toEqual({ kind: "floatScale", handle: "nw" });
  });

  it("浮动块内部 → 搬它", () => {
    expect(routePointerDown(route({ hasFloat: true, floatHit: "move" }))).toEqual({
      kind: "floatMove",
    });
  });

  it("点在浮动块外 → 落定它（这优先于拉新框/搬整层）", () => {
    const intents = [
      routePointerDown(route({ hasFloat: true, floatHit: null })),
      routePointerDown(route({ hasFloat: true, floatHit: null, tool: "move", hitLayerId: "L1" })),
    ];
    for (const intent of intents) expect(intent).toEqual({ kind: "commitFloat" });
  });
});

describe("文字（T）不经过路由", () => {
  it("任何按下都是 none（落层由手势执行器直接处理）", () => {
    expect(routePointerDown(route({ tool: "text" }))).toEqual({ kind: "none" });
    expect(routePointerDown(route({ tool: "text", selection: rectSel }))).toEqual({
      kind: "none",
    });
  });
});

describe("平铺模式锁：两级坐标动作一律拒", () => {
  it("框选 / 椭圆 / 移动 → none", () => {
    for (const tool of ["select", "ellipse", "move"] as const) {
      expect(routePointerDown(route({ tool, tileLock: true }))).toEqual({ kind: "none" });
    }
  });

  it("文字与未开锁时一切照旧", () => {
    expect(routePointerDown(route({ tool: "text", tileLock: true }))).toEqual({ kind: "none" });
    expect(routePointerDown(route({ tool: "select", tileLock: false }))).toEqual({
      kind: "newSelection",
    });
  });

  it("浮动块未落定时优先落定（tileLock 也不能把浮块留在画布上）", () => {
    const intent = routePointerDown(route({ hasFloat: true, floatHit: null, tileLock: true }));
    expect(intent).toEqual({ kind: "commitFloat" });
  });
});
