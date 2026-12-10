// @vitest-environment happy-dom
import { afterEach, describe, expect, it } from "vitest";
import { useLayerPlugin } from "./layer";
import { layerKeys, layerOf, mountPlugin, type LayerKeys, type MountedPlugin } from "./pluginTestKit";

let mounted: MountedPlugin<LayerKeys> | null = null;
function mount(over: Partial<LayerKeys> = {}) {
  const keys = layerKeys(over);
  mounted = mountPlugin(useLayerPlugin, keys);
  return { p: mounted, keys };
}
afterEach(() => {
  mounted?.unmount();
  mounted = null;
});

describe("图层插件", () => {
  it("命令 id 与菜单位置（组与子菜单）", () => {
    const { p } = mount();
    expect(p.commands().map((c) => [c.id, c.menu?.group, c.menu?.order, c.menu?.submenu])).toEqual([
      ["layer.newBlank", 1, 1, undefined],
      ["layer.newCurve", 1, 2, undefined],
      ["layer.duplicate", 2, 1, undefined],
      ["layer.delete", 2, 2, undefined],
      ["layer.mergeDown", 2, 3, undefined],
      ["layer.moveUp", 3, 1, "排列"],
      ["layer.moveDown", 3, 2, "排列"],
      ["layer.visible", 4, 1, undefined],
      ["layer.lock", 4, 2, undefined],
      ["layer.mask.add", 5, 1, "图层蒙版"],
      ["layer.mask.edit", 5, 2, "图层蒙版"],
      ["layer.mask.enabled", 5, 3, "图层蒙版"],
      ["layer.mask.remove", 5, 4, "图层蒙版"],
      ["layer.editCurve", 6, 1, undefined],
      ["layer.rasterize", 6, 2, undefined],
      ["layer.rasterizeText", 6, 3, undefined],
    ]);
    expect(p.commands().every((c) => c.menu?.id === "layer")).toBe(true);
  });

  it("图层命令没有快捷键（Delete 是清除选区，不是删图层）", () => {
    const { p } = mount();
    expect(p.commands().filter((c) => c.shortcut !== undefined)).toEqual([]);
  });

  describe("新建与合并", () => {
    it("新建空白 / 曲线层 busy 时置灰，run 调对应函数", () => {
      const { p, keys } = mount();
      p.command("layer.newBlank").run();
      p.command("layer.newCurve").run();
      expect(keys.addBlankLayer).toHaveBeenCalledTimes(1);
      expect(keys.addCurveLayer).toHaveBeenCalledTimes(1);
      p.update(layerKeys({ busy: true }));
      expect(p.command("layer.newBlank").enabled).toBe(false);
      expect(p.command("layer.newCurve").enabled).toBe(false);
    });

    it("向下合并：无层可合或 busy 时置灰", () => {
      const { p, keys } = mount();
      expect(p.command("layer.mergeDown").enabled).toBe(true);
      p.command("layer.mergeDown").run();
      expect(keys.mergeDown).toHaveBeenCalledTimes(1);
      p.update(layerKeys({ canMergeDown: false }));
      expect(p.command("layer.mergeDown").enabled).toBe(false);
      p.update(layerKeys({ busy: true }));
      expect(p.command("layer.mergeDown").enabled).toBe(false);
    });
  });

  describe("作用于选中层的命令", () => {
    it("run 带着选中层的 id", () => {
      const { p, keys } = mount({ layer: layerOf({ id: "L7" }) });
      p.command("layer.duplicate").run();
      p.command("layer.delete").run();
      p.command("layer.moveUp").run();
      p.command("layer.moveDown").run();
      p.command("layer.visible").run();
      p.command("layer.lock").run();
      expect(keys.duplicate).toHaveBeenCalledWith("L7");
      expect(keys.remove).toHaveBeenCalledWith("L7");
      expect(keys.moveOrder).toHaveBeenNthCalledWith(1, "L7", 1);
      expect(keys.moveOrder).toHaveBeenNthCalledWith(2, "L7", -1);
      expect(keys.toggleVisible).toHaveBeenCalledWith("L7");
      expect(keys.toggleLock).toHaveBeenCalledWith("L7");
    });

    it("没有选中层时依赖它的命令全部置灰", () => {
      const { p } = mount({ layer: undefined });
      for (const id of [
        "layer.duplicate",
        "layer.delete",
        "layer.moveUp",
        "layer.moveDown",
        "layer.visible",
        "layer.lock",
        "layer.mask.add",
        "layer.mask.edit",
        "layer.mask.remove",
      ]) {
        expect(p.command(id).enabled, id).toBe(false);
      }
    });

    it("显示 / 锁定的勾选跟随选中层状态", () => {
      const { p } = mount({ layer: layerOf({ visible: true, locked: false }) });
      expect(p.command("layer.visible").checked).toBe(true);
      expect(p.command("layer.lock").checked).toBe(false);
      p.update(layerKeys({ layer: layerOf({ visible: false, locked: true }) }));
      expect(p.command("layer.visible").checked).toBe(false);
      expect(p.command("layer.lock").checked).toBe(true);
    });
  });

  describe("锁定层：不能删、不能作为上层合并走（编辑不受限）", () => {
    it("未锁定：删除 / 合并可用，hint 是常规说明", () => {
      const { p } = mount({ layer: layerOf({ id: "L1", name: "底图" }) });
      expect(p.command("layer.delete").enabled).toBe(true);
      expect(p.command("layer.delete").hint).toBe("删除选中图层");
      expect(p.command("layer.mergeDown").enabled).toBe(true);
    });

    it("锁定：删除 / 合并置灰，hint 给出带层名的解锁提示", () => {
      const { p } = mount({ layer: layerOf({ id: "L1", name: "底图", locked: true }) });
      expect(p.command("layer.delete").enabled).toBe(false);
      expect(p.command("layer.delete").hint).toBe("「底图」已锁定，先解锁再删除");
      expect(p.command("layer.mergeDown").enabled).toBe(false);
      expect(p.command("layer.mergeDown").hint).toBe("「底图」已锁定，先解锁再合并");
    });

    it("锁定只禁删除与合并：蒙版添加、复制、显隐等内容类命令照常可用", () => {
      const { p } = mount({ layer: layerOf({ id: "L1", locked: true }) });
      expect(p.command("layer.mask.add").enabled).toBe(true);
      expect(p.command("layer.duplicate").enabled).toBe(true);
      expect(p.command("layer.visible").enabled).toBe(true);
    });
  });

  describe("图层蒙版", () => {
    it("无蒙版：只能添加；有蒙版：只能编辑 / 删除", () => {
      const { p, keys } = mount({ layer: layerOf({ id: "L1" }) });
      expect(p.command("layer.mask.add").enabled).toBe(true);
      expect(p.command("layer.mask.edit").enabled).toBe(false);
      expect(p.command("layer.mask.remove").enabled).toBe(false);
      p.command("layer.mask.add").run();
      expect(keys.addMask).toHaveBeenCalledWith("L1");

      const masked = layerKeys({ layer: layerOf({ id: "L1", hasMask: true }) });
      p.update(masked);
      expect(p.command("layer.mask.add").enabled).toBe(false);
      expect(p.command("layer.mask.edit").enabled).toBe(true);
      expect(p.command("layer.mask.remove").enabled).toBe(true);
      p.command("layer.mask.remove").run();
      expect(masked.removeMask).toHaveBeenCalledWith("L1");
    });

    it("曲线层没有蒙版相关操作，添加蒙版的 hint 说明原因", () => {
      const { p } = mount({ layer: layerOf({ kind: "curve" }) });
      expect(p.command("layer.mask.add").enabled).toBe(false);
      expect(p.command("layer.mask.add").hint).toBe("曲线层是调整参数，没有像素可挂蒙版");
      expect(p.command("layer.mask.edit").enabled).toBe(false);
    });

    it("智能层可以添加蒙版：enabled，run 调 addMask", () => {
      const { p } = mount({ layer: layerOf({ id: "S1", kind: "smart" }) });
      const smart = layerKeys({ layer: layerOf({ id: "S1", kind: "smart" }) });
      expect(p.command("layer.mask.add").enabled).toBe(true);
      p.update(smart);
      expect(p.command("layer.mask.add").enabled).toBe(true);
      p.command("layer.mask.add").run();
      expect(smart.addMask).toHaveBeenCalledWith("S1");
    });

    it("文字层不能直接添加蒙版：置灰，hint 提示先栅格化", () => {
      const { p } = mount({ layer: layerOf({ id: "T1", kind: "text" }) });
      expect(p.command("layer.mask.add").enabled).toBe(false);
      expect(p.command("layer.mask.add").hint).toContain("栅格化");
    });

    it("编辑蒙版：checked = 正在编辑该层蒙版；run 进入 / 退出", () => {
      const layer = layerOf({ id: "L1", hasMask: true });
      const idle = layerKeys({ layer, maskEditId: null });
      const { p } = mount(idle);
      expect(p.command("layer.mask.edit").checked).toBe(false);
      p.command("layer.mask.edit").run();
      expect(idle.setMaskEdit).toHaveBeenCalledWith("L1");

      const editing = layerKeys({ layer, maskEditId: "L1" });
      p.update(editing);
      expect(p.command("layer.mask.edit").checked).toBe(true);
      p.command("layer.mask.edit").run();
      expect(editing.setMaskEdit).toHaveBeenCalledWith(null);
    });

    it("启用蒙版：没蒙版置灰；有蒙版时 checked = 正在遮挡画面；run 取反", () => {
      const { p } = mount({ layer: layerOf({ id: "L1" }) });
      expect(p.command("layer.mask.enabled").enabled).toBe(false);
      expect(p.command("layer.mask.enabled").checked).toBe(false);

      const on = layerKeys({ layer: layerOf({ id: "L1", hasMask: true }) });
      p.update(on);
      expect(p.command("layer.mask.enabled").enabled).toBe(true);
      expect(p.command("layer.mask.enabled").checked).toBe(true);
      p.command("layer.mask.enabled").run();
      expect(on.toggleMaskEnabled).toHaveBeenCalledWith("L1");

      p.update(layerKeys({ layer: layerOf({ id: "L1", hasMask: true, maskDisabled: true }) }));
      expect(p.command("layer.mask.enabled").enabled).toBe(true);
      expect(p.command("layer.mask.enabled").checked).toBe(false);
    });
  });

  describe("按层种类显隐", () => {
    it("编辑曲线…：选中层不是曲线层时隐藏", () => {
      const { p, keys } = mount({ layer: layerOf() });
      expect(p.command("layer.editCurve").hidden).toBe(true);
      p.update(layerKeys({ layer: undefined }));
      expect(p.command("layer.editCurve").hidden).toBe(true);
      const curve = layerKeys({ layer: layerOf({ id: "C1", kind: "curve" }) });
      p.update(curve);
      expect(p.command("layer.editCurve").hidden).toBe(false);
      p.command("layer.editCurve").run();
      expect(curve.editCurve).toHaveBeenCalledWith("C1");
      expect(keys.editCurve).not.toHaveBeenCalled();
    });

    it("栅格化智能对象：选中层不是智能图层时隐藏", () => {
      const { p } = mount({ layer: layerOf() });
      expect(p.command("layer.rasterize").hidden).toBe(true);
      const smart = layerKeys({ layer: layerOf({ id: "S1", kind: "smart" }) });
      p.update(smart);
      expect(p.command("layer.rasterize").hidden).toBe(false);
      p.command("layer.rasterize").run();
      expect(smart.rasterizeSmartLayer).toHaveBeenCalledWith("S1");
    });
  });
});
