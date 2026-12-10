// @vitest-environment happy-dom
import { afterEach, describe, expect, it } from "vitest";
import { buildMenus, mergeContributions, parseShortcut } from "../shell/commands";
import type { CommandDef, PluginContribution } from "../shell/contract";
import { useAiPlugin } from "./ai";
import { useEditPlugin } from "./edit";
import { useFilePlugin } from "./file";
import { useImagePlugin } from "./image";
import { useLayerPlugin } from "./layer";
import {
  aiKeys,
  editKeys,
  fileKeys,
  imageKeys,
  layerKeys,
  layerOf,
  mountPlugin,
  selectKeys,
  viewKeys,
  type MountedPlugin,
} from "./pluginTestKit";
import { useSelectPlugin } from "./select";
import { useViewPlugin } from "./view";

/** 全体插件装配：和容器里同样的顺序合并，锁「没有重复 id / 没有快捷键冲突 / 菜单骨架」。 */

interface AllKeys {
  file: ReturnType<typeof fileKeys>;
  edit: ReturnType<typeof editKeys>;
  select: ReturnType<typeof selectKeys>;
  image: ReturnType<typeof imageKeys>;
  layer: ReturnType<typeof layerKeys>;
  view: ReturnType<typeof viewKeys>;
  ai: ReturnType<typeof aiKeys>;
}

function useAll(k: AllKeys): PluginContribution {
  return mergeContributions([
    useFilePlugin(k.file),
    useEditPlugin(k.edit),
    useSelectPlugin(k.select),
    useImagePlugin(k.image),
    useLayerPlugin(k.layer),
    useViewPlugin(k.view),
    useAiPlugin(k.ai),
  ]);
}

function allKeys(): AllKeys {
  return {
    file: fileKeys(),
    edit: editKeys(),
    select: selectKeys(),
    image: imageKeys(),
    layer: layerKeys(),
    view: viewKeys(),
    ai: aiKeys(),
  };
}

let mounted: MountedPlugin<AllKeys> | null = null;
afterEach(() => {
  mounted?.unmount();
  mounted = null;
});

function shortcutsOf(command: CommandDef): string[] {
  if (command.shortcut === undefined) return [];
  return Array.isArray(command.shortcut) ? command.shortcut : [command.shortcut];
}

/** 把快捷键规范化成可比较的字符串（修饰键顺序、大小写无关） */
function normalized(shortcut: string): string {
  const p = parseShortcut(shortcut);
  return `${p.ctrl ? "ctrl+" : ""}${p.shift ? "shift+" : ""}${p.alt ? "alt+" : ""}${p.key}`;
}

describe("插件装配", () => {
  it("合并不抛（没有重复命令 id），命令数与登记一致", () => {
    mounted = mountPlugin(useAll, allKeys());
    const ids = mounted.commands().map((c) => c.id);
    expect(new Set(ids).size).toBe(ids.length);
    expect(ids.length).toBeGreaterThan(30);
  });

  it("每条命令都有标题；进菜单的命令菜单 id 合法、组号与顺序是数字", () => {
    mounted = mountPlugin(useAll, allKeys());
    const menuIds = new Set(["edit", "image", "layer", "select", "ai", "view"]);
    for (const c of mounted.commands()) {
      expect(c.title, c.id).not.toBe("");
      if (c.menu) {
        expect(menuIds.has(c.menu.id), c.id).toBe(true);
        expect(Number.isFinite(c.menu.group), c.id).toBe(true);
        expect(Number.isFinite(c.menu.order), c.id).toBe(true);
      }
    }
  });

  it("没有两条可见命令共用同一个快捷键", () => {
    // 逐帧素材 + 选中智能层 + 失败层：让条件显隐的命令尽量都可见
    const keys = allKeys();
    keys.file = fileKeys({ smartLayerId: "S1", failedLayerCount: 1 });
    keys.layer = layerKeys({ layer: layerOf({ kind: "smart" }) });
    mounted = mountPlugin(useAll, keys);
    const visible = mounted.commands().filter((c) => c.hidden !== true);
    const seen = new Map<string, string>();
    for (const c of visible) {
      for (const s of shortcutsOf(c)) {
        const key = normalized(s);
        const owner = seen.get(key);
        expect(owner, `快捷键 ${s} 同时被 ${owner} 与 ${c.id} 使用`).toBeUndefined();
        seen.set(key, c.id);
      }
    }
    // 至少要有这些命令型快捷键（防止测试因没登记而空转）
    expect(seen.size).toBeGreaterThanOrEqual(12);
  });

  it("全部命令型快捷键键位与重构前一致（逐键锁）", () => {
    mounted = mountPlugin(useAll, allKeys());
    const table = Object.fromEntries(
      mounted
        .commands()
        .filter((c) => c.shortcut !== undefined)
        .map((c) => [c.id, shortcutsOf(c)])
    );
    expect(table).toEqual({
      "edit.undo": ["Ctrl+Z"],
      "edit.redo": ["Ctrl+Y", "Ctrl+Shift+Z"],
      "edit.cut": ["Ctrl+X"],
      "edit.copy": ["Ctrl+C"],
      "edit.paste": ["Ctrl+V"],
      "edit.clear": ["Delete", "Backspace"],
      "select.all": ["Ctrl+A"],
      "select.deselect": ["Ctrl+D"],
      "view.ruler": ["Ctrl+R"],
      "view.guides": ["Ctrl+Semicolon"],
      "view.gridSnap": ["Ctrl+Quote"],
      "view.maskOverlay": ["\\", "Shift+|"],
    });
  });

  it("菜单骨架：按固定顺序（本产品无窗口菜单）", () => {
    mounted = mountPlugin(useAll, allKeys());
    const menus = buildMenus(mounted.commands());
    expect(menus.map((m) => m.title)).toEqual(["编辑", "图像", "图层", "选择", "视图"]);
  });

  it("面板坞两块面板：属性 / 图层；图层 grow、没有默认折叠的面板", () => {
    mounted = mountPlugin(useAll, allKeys());
    const panels = mounted.panels();
    expect(panels.map((p) => [p.id, p.title])).toEqual([
      ["properties", "属性"],
      ["layers", "图层"],
    ]);
    expect(panels.filter((p) => p.grow === true).map((p) => p.id)).toEqual(["layers"]);
    expect(panels.filter((p) => p.defaultCollapsed === true)).toEqual([]);
  });

  it("面板里用到的命令都已登记（图标条 / 右键菜单 / 属性面板 / 锁定开关）", () => {
    mounted = mountPlugin(useAll, allKeys());
    const ids = new Set(mounted.commands().map((c) => c.id));
    const used = [
      "layer.newBlank", "layer.newCurve", "layer.mask.add", "layer.mergeDown", "layer.duplicate", "layer.delete",
      "layer.moveUp", "layer.moveDown", "layer.visible", "layer.lock", "layer.mask.edit", "layer.mask.remove",
      "layer.editCurve", "layer.rasterize", "file.exportSmart", "file.exportProjectFile", "file.exportAssetPackage",
      "ai.removeSplit", "ai.inpaint", "edit.flipH", "edit.flipV",
    ];
    for (const id of used) expect(ids.has(id), id).toBe(true);
  });

  it("容器取用的几条命令都已登记（浮动条反选）；没有关闭命令（产品就是编辑器）", () => {
    mounted = mountPlugin(useAll, allKeys());
    const ids = mounted.commands().map((c) => c.id);
    for (const id of ["select.invert"]) {
      expect(ids).toContain(id);
    }
    expect(ids).not.toContain("file.close");
  });
});
