import { describe, expect, it } from "vitest";
import type { CommandDef, PanelDef } from "./contract";
import type { KeyLike, MenuEntry } from "./commands";
import {
  MENUS,
  buildMenus,
  findCommandForKey,
  formatShortcut,
  matchShortcut,
  mergeContributions,
  parseShortcut,
  requireCommand,
} from "./commands";

/** 造一条命令；未给的字段保持缺省（run 为空函数）。 */
function cmd(id: string, over: Partial<CommandDef> = {}): CommandDef {
  return { id, title: id, run: () => {}, ...over };
}

/** 造一个面板。 */
function panel(id: string, order: number): PanelDef {
  return { id, title: id, order, render: () => null };
}

/** 造一个键盘事件，默认无修饰键。 */
function keyEvent(key: string, over: Partial<KeyLike> = {}): KeyLike {
  return { key, ctrlKey: false, metaKey: false, shiftKey: false, altKey: false, ...over };
}

/** 把菜单项压成可读结构：分隔线 "-"、命令写 id、子菜单写 {submenu, entries}，便于整体断言。 */
function describeEntries(entries: MenuEntry[]): unknown[] {
  return entries.map((e) => {
    if (e.kind === "separator") return "-";
    if (e.kind === "command") return e.command.id;
    return { submenu: e.title, entries: describeEntries(e.entries) };
  });
}

describe("MENUS", () => {
  it("顶栏菜单的顺序与标题", () => {
    expect(MENUS).toEqual([
      { id: "ai", title: "AI" },
      { id: "edit", title: "编辑" },
      { id: "image", title: "图像" },
      { id: "layer", title: "图层" },
      { id: "select", title: "选择" },
      { id: "view", title: "视图" },
      { id: "window", title: "窗口" },
    ]);
  });
});

describe("mergeContributions", () => {
  it("命令保持登记顺序，跨插件按插件顺序拼接", () => {
    const { commands } = mergeContributions([
      { commands: [cmd("a"), cmd("b")] },
      { commands: [cmd("c")] },
    ]);
    expect(commands.map((c) => c.id)).toEqual(["a", "b", "c"]);
  });

  it("面板按 order 升序，同 order 保持登记顺序", () => {
    const { panels } = mergeContributions([
      { panels: [panel("p1", 2), panel("p2", 1)] },
      { panels: [panel("p3", 2), panel("p4", 1)] },
    ]);
    expect(panels.map((p) => p.id)).toEqual(["p2", "p4", "p1", "p3"]);
  });

  it("重复命令 id 抛错，且错误信息包含该 id", () => {
    expect(() =>
      mergeContributions([{ commands: [cmd("edit.undo")] }, { commands: [cmd("edit.undo")] }]),
    ).toThrow(/edit\.undo/);
  });

  it("同一插件内重复命令 id 也抛错", () => {
    expect(() => mergeContributions([{ commands: [cmd("x"), cmd("x")] }])).toThrow(/x/);
  });

  it("重复面板 id 抛错，且错误信息包含该 id", () => {
    expect(() =>
      mergeContributions([{ panels: [panel("layers", 1)] }, { panels: [panel("layers", 2)] }]),
    ).toThrow(/layers/);
  });

  it("commands / panels 缺省的登记项不报错", () => {
    const merged = mergeContributions([{}, { commands: [cmd("a")] }, {}]);
    expect(merged.commands.map((c) => c.id)).toEqual(["a"]);
    expect(merged.panels).toEqual([]);
  });

  it("空列表得到空结果", () => {
    expect(mergeContributions([])).toEqual({ commands: [], panels: [], overlays: [] });
  });

  it("叠加层保持登记顺序，重复 id 抛错", () => {
    const overlay = (id: string) => ({ id, render: () => null });
    const merged = mergeContributions([{ overlays: [overlay("a")] }, { overlays: [overlay("b")] }]);
    expect(merged.overlays.map((o) => o.id)).toEqual(["a", "b"]);
    expect(() => mergeContributions([{ overlays: [overlay("a")] }, { overlays: [overlay("a")] }])).toThrow(/a/);
  });
});

describe("buildMenus", () => {
  it("按 MENUS 顺序输出，与登记顺序无关，标题取自 MENUS", () => {
    const menus = buildMenus([
      cmd("view.x", { menu: { id: "view", group: 0, order: 0 } }),
      cmd("file.x", { menu: { id: "edit", group: 0, order: 0 } }),
    ]);
    expect(menus.map((m) => m.id)).toEqual(["edit", "view"]);
    expect(menus[0].title).toBe("编辑");
    expect(menus[1].title).toBe("视图");
  });

  it("没有可见命令的菜单不输出", () => {
    const menus = buildMenus([cmd("file.x", { menu: { id: "edit", group: 0, order: 0 } })]);
    expect(menus.map((m) => m.id)).toEqual(["edit"]);
  });

  it("hidden 的命令与没有 menu 的命令都不出现；只剩隐藏命令的菜单整个不输出", () => {
    const menus = buildMenus([
      cmd("edit.a", { menu: { id: "edit", group: 0, order: 0 }, hidden: true }),
      cmd("edit.b"),
      cmd("edit.c", { menu: { id: "edit", group: 0, order: 1 } }),
      cmd("view.a", { menu: { id: "view", group: 0, order: 0 }, hidden: true }),
    ]);
    expect(menus.map((m) => m.id)).toEqual(["edit"]);
    expect(describeEntries(menus[0].entries)).toEqual(["edit.c"]);
  });

  it("组内按 order 升序，order 相同按登记顺序", () => {
    const menus = buildMenus([
      cmd("x", { menu: { id: "edit", group: 0, order: 2 } }),
      cmd("y", { menu: { id: "edit", group: 0, order: 1 } }),
      cmd("z", { menu: { id: "edit", group: 0, order: 2 } }),
      cmd("w", { menu: { id: "edit", group: 0, order: 1 } }),
    ]);
    expect(describeEntries(menus[0].entries)).toEqual(["y", "w", "x", "z"]);
  });

  it("按 group 升序，相邻两组之间恰好一条分隔线", () => {
    const menus = buildMenus([
      cmd("b", { menu: { id: "edit", group: 1, order: 0 } }),
      cmd("a", { menu: { id: "edit", group: 0, order: 0 } }),
      cmd("c", { menu: { id: "edit", group: 2, order: 0 } }),
    ]);
    expect(describeEntries(menus[0].entries)).toEqual(["a", "-", "b", "-", "c"]);
  });

  it("同组内不插分隔线；单组时没有任何分隔线", () => {
    const menus = buildMenus([
      cmd("a", { menu: { id: "edit", group: 0, order: 0 } }),
      cmd("b", { menu: { id: "edit", group: 0, order: 1 } }),
    ]);
    expect(describeEntries(menus[0].entries)).toEqual(["a", "b"]);
  });

  it("隐藏的中间组不产生多余分隔线，结果无首尾、无连续分隔线", () => {
    const menus = buildMenus([
      cmd("a", { menu: { id: "edit", group: 0, order: 0 } }),
      cmd("h", { menu: { id: "edit", group: 1, order: 0 }, hidden: true }),
      cmd("c", { menu: { id: "edit", group: 2, order: 0 } }),
    ]);
    expect(describeEntries(menus[0].entries)).toEqual(["a", "-", "c"]);
  });

  it("enabled 为 false 的命令照常出现在菜单里", () => {
    const menus = buildMenus([
      cmd("a", { menu: { id: "edit", group: 0, order: 0 }, enabled: false }),
    ]);
    expect(describeEntries(menus[0].entries)).toEqual(["a"]);
  });

  it("子菜单归并：同标题合成一条，位置在其最靠前成员处，内部按 order 排", () => {
    const menus = buildMenus([
      cmd("s_late", { menu: { id: "edit", group: 0, order: 5, submenu: "导出" } }),
      cmd("p1", { menu: { id: "edit", group: 0, order: 1 } }),
      cmd("s_mid", { menu: { id: "edit", group: 0, order: 7, submenu: "导出" } }),
      cmd("p2", { menu: { id: "edit", group: 0, order: 9 } }),
    ]);
    // 排序后：p1(1)、s_late(5)、s_mid(7)、p2(9)，子菜单占据 s_late 的位置
    expect(describeEntries(menus[0].entries)).toEqual([
      "p1",
      { submenu: "导出", entries: ["s_late", "s_mid"] },
      "p2",
    ]);
  });

  it("子菜单内部按 order 排序，order 相同按登记顺序", () => {
    const menus = buildMenus([
      cmd("a3", { menu: { id: "edit", group: 0, order: 3, submenu: "X" } }),
      cmd("b1", { menu: { id: "edit", group: 0, order: 1, submenu: "X" } }),
      cmd("c3", { menu: { id: "edit", group: 0, order: 3, submenu: "X" } }),
    ]);
    expect(describeEntries(menus[0].entries)).toEqual([
      { submenu: "X", entries: ["b1", "a3", "c3"] },
    ]);
  });

  it("同标题但不同 group 是两个子菜单，中间有分隔线", () => {
    const menus = buildMenus([
      cmd("s1", { menu: { id: "edit", group: 0, order: 0, submenu: "X" } }),
      cmd("s2", { menu: { id: "edit", group: 1, order: 0, submenu: "X" } }),
    ]);
    expect(describeEntries(menus[0].entries)).toEqual([
      { submenu: "X", entries: ["s1"] },
      "-",
      { submenu: "X", entries: ["s2"] },
    ]);
  });

  it("不同子菜单标题各自成一条", () => {
    const menus = buildMenus([
      cmd("s1", { menu: { id: "edit", group: 0, order: 0, submenu: "A" } }),
      cmd("s2", { menu: { id: "edit", group: 0, order: 1, submenu: "B" } }),
    ]);
    expect(describeEntries(menus[0].entries)).toEqual([
      { submenu: "A", entries: ["s1"] },
      { submenu: "B", entries: ["s2"] },
    ]);
  });

  it("登记顺序作为最后的排序依据", () => {
    const menus = buildMenus([
      cmd("first", { menu: { id: "view", group: 0, order: 0 } }),
      cmd("second", { menu: { id: "view", group: 0, order: 0 } }),
      cmd("third", { menu: { id: "view", group: 0, order: 0 } }),
    ]);
    expect(describeEntries(menus[0].entries)).toEqual(["first", "second", "third"]);
  });
});

describe("parseShortcut", () => {
  it("修饰键 Ctrl+Z 解析为 ctrl 与小写键", () => {
    expect(parseShortcut("Ctrl+Z")).toEqual({ ctrl: true, shift: false, alt: false, key: "z" });
  });

  it("修饰键不分大小写，可多个组合", () => {
    expect(parseShortcut("ctrl+shift+z")).toEqual({ ctrl: true, shift: true, alt: false, key: "z" });
    expect(parseShortcut("ALT+Ctrl+Shift+Z")).toEqual({ ctrl: true, shift: true, alt: true, key: "z" });
  });

  it("单独的键名也转小写", () => {
    expect(parseShortcut("Delete").key).toBe("delete");
    expect(parseShortcut("Alt+ArrowLeft")).toEqual({ ctrl: false, shift: false, alt: true, key: "arrowleft" });
  });

  it("键本身是加号：Ctrl++ 与单独的 +", () => {
    expect(parseShortcut("Ctrl++")).toEqual({ ctrl: true, shift: false, alt: false, key: "+" });
    expect(parseShortcut("+")).toEqual({ ctrl: false, shift: false, alt: false, key: "+" });
  });

  it("反斜杠键保持原样", () => {
    expect(parseShortcut("\\").key).toBe("\\");
  });

  it("带引号的物理键名按小写解析", () => {
    expect(parseShortcut("Ctrl+Quote").key).toBe("quote");
  });

  it("未知修饰键抛错，错误信息包含原字符串", () => {
    expect(() => parseShortcut("Foo+Z")).toThrow(/Foo\+Z/);
    expect(() => parseShortcut("Meta+Z")).toThrow(/Meta\+Z/);
  });

  it("空字符串抛错", () => {
    expect(() => parseShortcut("")).toThrow();
  });
});

describe("matchShortcut", () => {
  it("Ctrl+Z 命中 ctrlKey，也命中 metaKey（Mac 的 Cmd）", () => {
    expect(matchShortcut(keyEvent("z", { ctrlKey: true }), "Ctrl+Z")).toBe(true);
    expect(matchShortcut(keyEvent("z", { metaKey: true }), "Ctrl+Z")).toBe(true);
  });

  it("没按 Ctrl 不命中；快捷键要求 Ctrl 而事件没有时不命中", () => {
    expect(matchShortcut(keyEvent("z"), "Ctrl+Z")).toBe(false);
    expect(matchShortcut(keyEvent("z", { ctrlKey: true }), "Z")).toBe(false);
  });

  it("多按了 Shift 不命中；shift 必须与事件完全相等", () => {
    expect(matchShortcut(keyEvent("z", { ctrlKey: true, shiftKey: true }), "Ctrl+Z")).toBe(false);
    expect(matchShortcut(keyEvent("z", { ctrlKey: true }), "Ctrl+Shift+Z")).toBe(false);
  });

  it("Ctrl+Shift+Z 需要同时按 Shift", () => {
    expect(matchShortcut(keyEvent("z", { ctrlKey: true, shiftKey: true }), "Ctrl+Shift+Z")).toBe(true);
  });

  it("alt 必须与事件完全相等", () => {
    expect(matchShortcut(keyEvent("ArrowLeft", { altKey: true }), "Alt+ArrowLeft")).toBe(true);
    expect(matchShortcut(keyEvent("ArrowLeft"), "Alt+ArrowLeft")).toBe(false);
    expect(matchShortcut(keyEvent("ArrowLeft", { altKey: true }), "ArrowLeft")).toBe(false);
  });

  it("按 code 命中物理键位：key 是符号但 code 是 Quote", () => {
    expect(matchShortcut({ key: "'", code: "Quote", ctrlKey: true, metaKey: false, shiftKey: false, altKey: false }, "Ctrl+Quote")).toBe(true);
  });

  it("按 code 命中 Semicolon", () => {
    expect(matchShortcut({ key: ";", code: "Semicolon", ctrlKey: true, metaKey: false, shiftKey: false, altKey: false }, "Ctrl+Semicolon")).toBe(true);
  });

  it("Delete、ArrowLeft 按 key 命中；无 code 字段也不报错", () => {
    expect(matchShortcut(keyEvent("Delete"), "Delete")).toBe(true);
    expect(matchShortcut(keyEvent("ArrowLeft"), "ArrowLeft")).toBe(true);
  });

  it("反斜杠键命中", () => {
    expect(matchShortcut(keyEvent("\\"), "\\")).toBe(true);
  });

  it("大小写：key 为大写 Z 时，无 Shift 命中 Ctrl+Z；有 Shift 不命中", () => {
    expect(matchShortcut(keyEvent("Z", { ctrlKey: true, shiftKey: false }), "Ctrl+Z")).toBe(true);
    expect(matchShortcut(keyEvent("Z", { ctrlKey: true, shiftKey: true }), "Ctrl+Z")).toBe(false);
  });
});

describe("findCommandForKey", () => {
  it("返回第一条匹配的命令，runnable 为 true", () => {
    const found = findCommandForKey(
      [cmd("a", { shortcut: "Ctrl+Z" }), cmd("b", { shortcut: "Ctrl+Z" })],
      keyEvent("z", { ctrlKey: true }),
    );
    expect(found?.command.id).toBe("a");
    expect(found?.runnable).toBe(true);
  });

  it("数组快捷键任一命中即可", () => {
    const found = findCommandForKey(
      [cmd("redo", { shortcut: ["Ctrl+Y", "Ctrl+Shift+Z"] })],
      keyEvent("Z", { ctrlKey: true, shiftKey: true }),
    );
    expect(found?.command.id).toBe("redo");
  });

  it("hidden 的命令跳过，继续找后面的", () => {
    const found = findCommandForKey(
      [cmd("a", { shortcut: "Ctrl+Z", hidden: true }), cmd("b", { shortcut: "Ctrl+Z" })],
      keyEvent("z", { ctrlKey: true }),
    );
    expect(found?.command.id).toBe("b");
  });

  it("disabled 命令仍返回（runnable 为 false），不继续往后找", () => {
    const found = findCommandForKey(
      [cmd("a", { shortcut: "Ctrl+Z", enabled: false }), cmd("b", { shortcut: "Ctrl+Z" })],
      keyEvent("z", { ctrlKey: true }),
    );
    expect(found?.command.id).toBe("a");
    expect(found?.runnable).toBe(false);
  });

  it("没有 shortcut 的命令永不匹配", () => {
    expect(findCommandForKey([cmd("a")], keyEvent("z", { ctrlKey: true }))).toBeNull();
  });

  it("只有 hidden 的命令匹配时返回 null", () => {
    expect(
      findCommandForKey([cmd("a", { shortcut: "Ctrl+Z", hidden: true })], keyEvent("z", { ctrlKey: true })),
    ).toBeNull();
  });

  it("没有任何命令认这个键时返回 null", () => {
    expect(
      findCommandForKey([cmd("a", { shortcut: "Ctrl+Z" })], keyEvent("x", { ctrlKey: true })),
    ).toBeNull();
  });
});

describe("formatShortcut", () => {
  it("Ctrl+Z 原样显示", () => {
    expect(formatShortcut("Ctrl+Z")).toBe("Ctrl+Z");
  });

  it("小写组合按固定顺序 Ctrl、Shift、Alt 大写显示", () => {
    expect(formatShortcut("ctrl+shift+z")).toBe("Ctrl+Shift+Z");
    expect(formatShortcut("Alt+Shift+Ctrl+Z")).toBe("Ctrl+Shift+Alt+Z");
  });

  it("Delete 与 Escape 的显示名", () => {
    expect(formatShortcut("Delete")).toBe("Delete");
    expect(formatShortcut("Escape")).toBe("Esc");
  });

  it("引号与方向键的显示名", () => {
    expect(formatShortcut("Ctrl+Quote")).toBe("Ctrl+'");
    expect(formatShortcut("ArrowLeft")).toBe("←");
    expect(formatShortcut("Alt+ArrowDown")).toBe("Alt+↓");
  });

  it("空格键显示为 Space", () => {
    expect(formatShortcut("Ctrl+Space")).toBe("Ctrl+Space");
    expect(formatShortcut("Ctrl+ ")).toBe("Ctrl+Space");
  });

  it("反斜杠原样显示为单个反斜杠", () => {
    expect(formatShortcut("\\")).toBe("\\");
  });

  it("多个快捷键只显示第一个", () => {
    expect(formatShortcut(["Ctrl+Y", "Ctrl+Shift+Z"])).toBe("Ctrl+Y");
  });

  it("undefined 或空数组得到空串", () => {
    expect(formatShortcut(undefined)).toBe("");
    expect(formatShortcut([])).toBe("");
  });
});

describe("requireCommand", () => {
  it("按 id 取到登记的命令", () => {
    const a = cmd("a");
    expect(requireCommand([cmd("x"), a], "a")).toBe(a);
  });

  it("没登记 = 装配错误，直接抛出并带上 id", () => {
    expect(() => requireCommand([cmd("x")], "missing")).toThrow("missing");
  });
});
