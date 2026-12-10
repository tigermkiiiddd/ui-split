// @vitest-environment happy-dom
import { afterEach, describe, expect, it, vi } from "vitest";
import { makeMask } from "../../../image/selection";
import { useSelectPlugin } from "./select";
import { mountPlugin, selectKeys, type MountedPlugin, type SelectKeys } from "./pluginTestKit";

let mounted: MountedPlugin<SelectKeys> | null = null;
function mount(over: Partial<SelectKeys> = {}) {
  const keys = selectKeys(over);
  mounted = mountPlugin(useSelectPlugin, keys);
  return { p: mounted, keys };
}
afterEach(() => {
  mounted?.unmount();
  mounted = null;
});

describe("选择插件", () => {
  it("命令 id、菜单位置与快捷键", () => {
    const { p } = mount();
    expect(p.commands().map((c) => [c.id, c.menu, c.shortcut])).toEqual([
      ["select.all", { id: "select", group: 1, order: 1 }, "Ctrl+A"],
      ["select.deselect", { id: "select", group: 1, order: 2 }, "Ctrl+D"],
      ["select.invert", { id: "select", group: 1, order: 3 }, undefined],
    ]);
  });

  it("全选 / 取消选择调对应函数", () => {
    const { p, keys } = mount();
    p.command("select.all").run();
    p.command("select.deselect").run();
    expect(keys.selectAll).toHaveBeenCalledTimes(1);
    expect(keys.deselect).toHaveBeenCalledTimes(1);
  });

  it("反选：无选区 disabled，有选区可用", () => {
    const { p } = mount();
    expect(p.command("select.invert").enabled).toBe(false);
    p.update(selectKeys({ selection: { kind: "rect", rect: { x: 0, y: 0, w: 1, h: 1 } } }));
    expect(p.command("select.invert").enabled).toBe(true);
  });

  it("反选：矩形选区 run 后变成补集掩码", () => {
    const setSelectionMask = vi.fn();
    const { p } = mount({
      selection: { kind: "rect", rect: { x: 0, y: 0, w: 2, h: 4 } },
      canvas: { w: 4, h: 4 },
      setSelectionMask,
    });
    p.command("select.invert").run();
    expect(setSelectionMask).toHaveBeenCalledTimes(1);
    const mask = setSelectionMask.mock.calls[0][0];
    expect(mask.w).toBe(4);
    expect(mask.h).toBe(4);
    // 左半（x<2）原本选中 → 反选后 0；右半 → 255
    expect(mask.data[0]).toBe(0);
    expect(mask.data[1]).toBe(0);
    expect(mask.data[2]).toBe(255);
    expect(mask.data[3]).toBe(255);
  });

  it("反选：掩码选区 run 后取补", () => {
    const src = makeMask(2, 1);
    src.data[0] = 255;
    const setSelectionMask = vi.fn();
    const { p } = mount({ selection: { kind: "mask", mask: src }, canvas: { w: 2, h: 1 }, setSelectionMask });
    p.command("select.invert").run();
    const mask = setSelectionMask.mock.calls[0][0];
    expect(Array.from(mask.data)).toEqual([0, 255]);
  });

  it("反选：原来是全选 = 反选后为空 = 清除选区", () => {
    const setSelectionMask = vi.fn();
    const { p } = mount({
      selection: { kind: "rect", rect: { x: 0, y: 0, w: 4, h: 4 } },
      canvas: { w: 4, h: 4 },
      setSelectionMask,
    });
    p.command("select.invert").run();
    expect(setSelectionMask).toHaveBeenCalledWith(null);
  });
});
