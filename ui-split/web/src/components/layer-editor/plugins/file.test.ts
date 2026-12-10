// @vitest-environment happy-dom
import { afterEach, describe, expect, it } from "vitest";
import { useFilePlugin } from "./file";
import { fileKeys, mountPlugin, type MountedPlugin, type FileKeys } from "./pluginTestKit";

let mounted: MountedPlugin<FileKeys> | null = null;
function mount(over: Partial<FileKeys> = {}) {
  const keys = fileKeys(over);
  mounted = mountPlugin(useFilePlugin, keys);
  return { p: mounted, keys };
}
afterEach(() => {
  mounted?.unmount();
  mounted = null;
});

describe("文件插件", () => {
  it("登记的命令 id 集合（导出命令常驻菜单；没有关闭命令）", () => {
    const { p } = mount();
    expect(p.commands().map((c) => c.id)).toEqual([
      "file.exportAssetPackage",
      "file.exportProjectFile",
      "file.exportSmart",
      "file.retryFailedLayers",
    ]);
  });

  it("没有「文件」菜单：导出两钮只走顶栏（不挂菜单）；智能对象/重试挂在「图层」菜单", () => {
    const { p } = mount();
    const slots = p.commands().map((c) => [c.id, c.menu?.id]);
    expect(slots).toEqual([
      ["file.exportAssetPackage", undefined],
      ["file.exportProjectFile", undefined],
      ["file.exportSmart", "layer"],
      ["file.retryFailedLayers", "layer"],
    ]);
  });

  it("没有为导出等命令登记快捷键（键位不变：原来就没有）", () => {
    const { p } = mount();
    expect(p.commands().filter((c) => c.shortcut !== undefined)).toEqual([]);
  });

  describe("导出工程 / 下载素材包", () => {
    it("缺省（没有界面身份）**仍常驻**，但置灰（enabled=false）并说明怎么补", () => {
      // 隐藏 = 用户看不到这功能（2026-11-29 用户反馈）。命令必须一直在顶栏。
      const { p } = mount();
      const proj = p.command("file.exportProjectFile");
      const pkg = p.command("file.exportAssetPackage");
      expect(proj.hidden).not.toBe(true);
      expect(pkg.hidden).not.toBe(true);
      expect(proj.enabled).toBe(false);
      expect(pkg.enabled).toBe(false);
      // 置灰时要讲清缺什么，不静默。
      expect(proj.hint).toContain("没有选中界面");
      expect(pkg.hint).toContain("没有选中界面");
    });

    it("有界面身份时，草稿没开仍置灰；两者都齐才可用；run 调用的是同一个回调", () => {
      const keys = fileKeys({ hasScreen: true, hasDraft: false });
      mounted = mountPlugin(useFilePlugin, keys);
      // 有界面但草稿没开（界面还没图）：工程文件/素材包仍不可用，并说明缺的是图（不是界面）。
      expect(mounted.command("file.exportProjectFile").enabled).toBe(false);
      expect(mounted.command("file.exportProjectFile").hint).toContain("还没有图");
      expect(mounted.command("file.exportAssetPackage").enabled).toBe(false);
      expect(mounted.command("file.exportAssetPackage").hint).toContain("还没有图");

      const both = fileKeys({ hasScreen: true, hasDraft: true });
      mounted.update(both);
      expect(mounted.command("file.exportProjectFile").enabled).toBe(true);
      expect(mounted.command("file.exportAssetPackage").enabled).toBe(true);
      mounted.command("file.exportProjectFile").run();
      mounted.command("file.exportAssetPackage").run();
      expect(both.exportProjectFile).toHaveBeenCalledTimes(1);
      expect(both.exportAssetPackage).toHaveBeenCalledTimes(1);
    });

    it("标题取自文案表（不是写死的中文）", () => {
      const keys = fileKeys({ hasScreen: true, hasDraft: true });
      mounted = mountPlugin(useFilePlugin, keys);
      expect(mounted.command("file.exportProjectFile").title).toBe("导出工程");
      expect(mounted.command("file.exportAssetPackage").title).toBe("下载素材包");
    });
  });

  describe("导出", () => {
    it("导出智能对象高清：选中层不是智能图层时隐藏；是则按该层 id 导出", () => {
      const { p, keys } = mount();
      expect(p.command("file.exportSmart").hidden).toBe(true);
      const smart = fileKeys({ smartLayerId: "S1" });
      p.update(smart);
      expect(p.command("file.exportSmart").hidden).toBe(false);
      p.command("file.exportSmart").run();
      expect(smart.exportSmartLayer).toHaveBeenCalledWith("S1");
      expect(keys.exportSmartLayer).not.toHaveBeenCalled();
    });
  });

  describe("重试载入失败图层", () => {
    it("没有失败层时隐藏；有则显示并带失败数", () => {
      const { p } = mount();
      expect(p.command("file.retryFailedLayers").hidden).toBe(true);
      const failing = fileKeys({ failedLayerCount: 2 });
      p.update(failing);
      const cmd = p.command("file.retryFailedLayers");
      expect(cmd.hidden).toBe(false);
      expect(cmd.title).toContain("(2)");
      cmd.run();
      expect(failing.retryFailedLayers).toHaveBeenCalledTimes(1);
    });
  });

  it("没有关闭命令（删除壳层：关掉会退回不存在的空界面）", () => {
    const { p } = mount();
    expect(p.commands().some((c) => c.id === "file.close")).toBe(false);
  });
});
