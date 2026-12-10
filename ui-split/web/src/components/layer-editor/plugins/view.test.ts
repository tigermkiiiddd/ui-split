// @vitest-environment happy-dom
import { afterEach, describe, expect, it } from "vitest";
import { useViewPlugin } from "./view";
import { mountPlugin, viewKeys, type MountedPlugin, type ViewKeys } from "./pluginTestKit";

let mounted: MountedPlugin<ViewKeys> | null = null;
function mount(over: Partial<ViewKeys> = {}) {
  const keys = viewKeys(over);
  mounted = mountPlugin(useViewPlugin, keys);
  return { p: mounted, keys };
}
afterEach(() => {
  mounted?.unmount();
  mounted = null;
});

describe("视图插件", () => {
  it("命令 id 与菜单位置", () => {
    const { p } = mount();
    expect(p.commands().map((c) => [c.id, c.menu?.group, c.menu?.order, c.menu?.submenu])).toEqual([
      ["view.fit", 1, 1, undefined],
      ["view.actualSize", 1, 2, undefined],
      ["view.zoom.0.25", 1, 3, "缩放"],
      ["view.zoom.0.5", 1, 4, "缩放"],
      ["view.zoom.1", 1, 5, "缩放"],
      ["view.zoom.2", 1, 6, "缩放"],
      ["view.ruler", 2, 1, undefined],
      ["view.guides", 2, 2, undefined],
      ["view.clearGuides", 2, 3, undefined],
      ["view.gridSnap", 2, 4, undefined],
      ["view.tile", 2, 5, undefined],
      ["view.maskOverlay", 3, 1, undefined],
    ]);
    expect(p.commands().every((c) => c.menu?.id === "view")).toBe(true);
  });

  it("快捷键键位与现状一致", () => {
    const { p } = mount();
    expect(
      Object.fromEntries(p.commands().filter((c) => c.shortcut !== undefined).map((c) => [c.id, c.shortcut]))
    ).toEqual({
      "view.ruler": "Ctrl+R",
      "view.guides": "Ctrl+Semicolon",
      "view.gridSnap": "Ctrl+Quote",
      "view.maskOverlay": ["\\", "Shift+|"],
    });
  });

  describe("缩放", () => {
    it("适合窗口 / 原始大小 / 各档位的 run", () => {
      const { p, keys } = mount();
      p.command("view.fit").run();
      p.command("view.actualSize").run();
      p.command("view.zoom.0.25").run();
      p.command("view.zoom.2").run();
      expect(keys.fitWindow).toHaveBeenCalledTimes(1);
      expect(keys.setZoom).toHaveBeenNthCalledWith(1, 1);
      expect(keys.setZoom).toHaveBeenNthCalledWith(2, 0.25);
      expect(keys.setZoom).toHaveBeenNthCalledWith(3, 2);
    });

    it("档位 title 是百分数，当前档位勾选", () => {
      const { p } = mount({ zoom: 0.5 });
      expect(p.commands().filter((c) => c.menu?.submenu === "缩放").map((c) => c.title)).toEqual([
        "25%",
        "50%",
        "100%",
        "200%",
      ]);
      expect(p.commands().filter((c) => c.checked === true && c.menu?.submenu === "缩放").map((c) => c.id)).toEqual([
        "view.zoom.0.5",
      ]);
    });
  });

  describe("勾选型开关", () => {
    it("标尺 / 参考线 / 网格吸附 / 平铺预览的 checked 跟随状态，run 取反", () => {
      const on = viewKeys({ rulerVisible: true, guidesVisible: true, gridEnabled: true, tileMode: true });
      const { p } = mount(on);
      expect(p.command("view.ruler").checked).toBe(true);
      expect(p.command("view.guides").checked).toBe(true);
      expect(p.command("view.gridSnap").checked).toBe(true);
      expect(p.command("view.tile").checked).toBe(true);
      p.command("view.ruler").run();
      p.command("view.guides").run();
      p.command("view.gridSnap").run();
      p.command("view.tile").run();
      expect(on.setRulerVisible).toHaveBeenCalledWith(false);
      expect(on.setGuidesVisible).toHaveBeenCalledWith(false);
      expect(on.setGridEnabled).toHaveBeenCalledWith(false);
      expect(on.setTileMode).toHaveBeenCalledWith(false);

      const off = viewKeys({ rulerVisible: false, guidesVisible: false, gridEnabled: false, tileMode: false });
      p.update(off);
      expect(p.command("view.ruler").checked).toBe(false);
      p.command("view.ruler").run();
      p.command("view.guides").run();
      p.command("view.gridSnap").run();
      p.command("view.tile").run();
      expect(off.setRulerVisible).toHaveBeenCalledWith(true);
      expect(off.setGuidesVisible).toHaveBeenCalledWith(true);
      expect(off.setGridEnabled).toHaveBeenCalledWith(true);
      expect(off.setTileMode).toHaveBeenCalledWith(true);
    });

    it("清除参考线：没有参考线时 disabled", () => {
      const { p, keys } = mount({ hasGuides: false });
      expect(p.command("view.clearGuides").enabled).toBe(false);
      const some = viewKeys({ hasGuides: true });
      p.update(some);
      expect(p.command("view.clearGuides").enabled).toBe(true);
      p.command("view.clearGuides").run();
      expect(some.clearGuides).toHaveBeenCalledTimes(1);
      expect(keys.clearGuides).not.toHaveBeenCalled();
    });

    it("蒙版覆盖层：只在蒙版编辑态可用；checked 跟随；run 取反", () => {
      const { p } = mount({ isMaskEditing: false });
      expect(p.command("view.maskOverlay").enabled).toBe(false);
      const editing = viewKeys({ isMaskEditing: true, maskOverlay: true });
      p.update(editing);
      expect(p.command("view.maskOverlay").enabled).toBe(true);
      expect(p.command("view.maskOverlay").checked).toBe(true);
      p.command("view.maskOverlay").run();
      expect(editing.setMaskOverlay).toHaveBeenCalledWith(false);
    });
  });
});
