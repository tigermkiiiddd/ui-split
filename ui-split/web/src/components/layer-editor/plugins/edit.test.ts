// @vitest-environment happy-dom
import { afterEach, describe, expect, it } from "vitest";
import { useEditPlugin } from "./edit";
import { editKeys, mountPlugin, type EditKeys, type MountedPlugin } from "./pluginTestKit";

let mounted: MountedPlugin<EditKeys> | null = null;
function mount(over: Partial<EditKeys> = {}) {
  const keys = editKeys(over);
  mounted = mountPlugin(useEditPlugin, keys);
  return { p: mounted, keys };
}
afterEach(() => {
  mounted?.unmount();
  mounted = null;
});

describe("编辑插件", () => {
  it("登记的命令 id 与菜单位置", () => {
    const { p } = mount();
    expect(p.commands().map((c) => [c.id, c.menu?.group, c.menu?.order, c.menu?.submenu])).toEqual([
      ["edit.undo", 1, 1, undefined],
      ["edit.redo", 1, 2, undefined],
      ["edit.cut", 2, 1, undefined],
      ["edit.copy", 2, 2, undefined],
      ["edit.paste", 2, 3, undefined],
      ["edit.clear", 2, 4, undefined],
      ["edit.flipH", 3, 1, "移动"],
      ["edit.flipV", 3, 2, "移动"],
    ]);
    expect(p.commands().every((c) => c.menu?.id === "edit")).toBe(true);
  });

  it("快捷键键位与现状一致", () => {
    const { p } = mount();
    expect(Object.fromEntries(p.commands().map((c) => [c.id, c.shortcut]))).toEqual({
      "edit.undo": "Ctrl+Z",
      "edit.redo": ["Ctrl+Y", "Ctrl+Shift+Z"],
      "edit.cut": "Ctrl+X",
      "edit.copy": "Ctrl+C",
      "edit.paste": "Ctrl+V",
      "edit.clear": ["Delete", "Backspace"],
      "edit.flipH": undefined,
      "edit.flipV": undefined,
    });
  });

  describe("撤销 / 重做", () => {
    it("enabled 随 canUndo / canRedo", () => {
      const { p } = mount({ canUndo: false, canRedo: true });
      expect(p.command("edit.undo").enabled).toBe(false);
      expect(p.command("edit.redo").enabled).toBe(true);
      p.update(editKeys({ canUndo: true, canRedo: false }));
      expect(p.command("edit.undo").enabled).toBe(true);
      expect(p.command("edit.redo").enabled).toBe(false);
    });

    it("run 走 loop 的 undo / redo", () => {
      const { p, keys } = mount();
      p.command("edit.undo").run();
      p.command("edit.redo").run();
      expect(keys.undo).toHaveBeenCalledTimes(1);
      expect(keys.redo).toHaveBeenCalledTimes(1);
    });
  });

  describe("剪贴板与清除", () => {
    it("剪切 / 复制 / 清除直接调对应处理函数，且没有额外的可用条件", () => {
      const { p, keys } = mount({ busy: true });
      for (const id of ["edit.cut", "edit.copy", "edit.clear"]) {
        expect(p.command(id).enabled).not.toBe(false);
        p.command(id).run();
      }
      expect(keys.cut).toHaveBeenCalledTimes(1);
      expect(keys.copy).toHaveBeenCalledTimes(1);
      expect(keys.clear).toHaveBeenCalledTimes(1);
    });

    it("粘贴：run 调 paste；busy 时置灰（与图层面板「＋粘贴」同口径）", () => {
      const { p, keys } = mount();
      expect(p.command("edit.paste").enabled).toBe(true);
      p.command("edit.paste").run();
      expect(keys.paste).toHaveBeenCalledTimes(1);
      p.update(editKeys({ busy: true }));
      expect(p.command("edit.paste").enabled).toBe(false);
    });
  });

  it("水平 / 垂直翻转分别按 h / v 翻选中层", () => {
    const { p, keys } = mount();
    p.command("edit.flipH").run();
    p.command("edit.flipV").run();
    expect(keys.flipLayer).toHaveBeenNthCalledWith(1, "h");
    expect(keys.flipLayer).toHaveBeenNthCalledWith(2, "v");
  });
});
