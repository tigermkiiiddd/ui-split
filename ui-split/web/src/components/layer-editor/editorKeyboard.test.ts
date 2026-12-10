// @vitest-environment happy-dom
import { act, createElement, type ComponentProps } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { useEditorKeyboard } from "./useEditorKeyboard";
import type { EditorTool } from "./useEditorLoop";
import type { CommandDef } from "./shell/contract";

vi.mock("./LayerStage", () => ({ LayerStage: () => null }));
// 编辑器挂载即订阅 SSE（草稿 drafts 回源）；jsdom 无 EventSource，测试里桩掉订阅
vi.mock("../../hooks/useServerEvents", () => ({ useServerEvents: () => undefined }));

import { LayerEditor } from "./LayerEditor";

/**
 * LayerEditor 键盘处理（「关闭与键盘」区块，window 捕获阶段 keydown）特征测试。
 *
 * 口径与怪癖：
 * - **工具键是 Photoshop 键位**（单源 tools/toolGroups.ts，拆层 7 组）：v 移动、m 选区（矩形/椭圆）、
 *   b 画笔（圆头/方头）、e 橡皮、Ctrl+T 变换（缩放）、t 文字、i 取色（常驻；按住 I = 临时取色）。
 *   字母 = 回到该工具上次用的模式；Shift+字母 = 换模式。裁掉的旧键（l/w/g/u…）按下不换工具（回归锁）。
 * - **按 I = 临时取色（tempPick）在 DOM 上不可观察**：它只改 `effTool`（画布光标/指针路由，
 *   都在 LayerStage——本文件 mock 成 null），rail 的 .on 看的是常驻 `tool`。所以这里只能锁
 *   「按 I 不切常驻工具」这一条可见事实；临时取色的可见效果完全锁不到。
 * - **fg/bg/笔刷大小/魔棒参数/调色板都是 localStorage 常驻**，跨挂载记忆——beforeEach
 *   清空 localStorage，保每条用例都从出厂默认出发（黑前景/白背景、笔刷 2、容差 32）。
 * - `lastEditorTool` / `lastToolModes` 是模块级变量，**跨挂载记忆上次工具与各工具的模式**：默认选中用例排在
 *   本文件最前，交互用例动手前一律 `ensureSelect()`（按 m）复位到矩形选区；要用方头画笔的用例自己按到方头。
 * - 焦点在输入框（INPUT/TEXTAREA/contentEditable）时处理器**提前 return**（不 stopPropagation、
 *   不 preventDefault、不劫持字母）；用「同键派发到 window 会换工具」做对照组，证明前一条
 *   不是"事件没到处理器"的假阴性。
 */

function makeProps(extra?: Partial<ComponentProps<typeof LayerEditor>>): ComponentProps<typeof LayerEditor> {
  return {
    screenId: "scr_1",
    ...extra,
  };
}

let root: Root | null = null;
let host: HTMLDivElement;

function mountEditor(extra?: Partial<ComponentProps<typeof LayerEditor>>) {
  const props = makeProps(extra);
  act(() => {
    root = createRoot(host);
    root.render(createElement(LayerEditor, props));
  });
}

/** 派发一个 keydown 到 window（编辑器的处理器挂在 window 捕获阶段，target=window 不算 typing）。 */
function pressKey(key: string, code?: string) {
  act(() => {
    window.dispatchEvent(new KeyboardEvent("keydown", { key, code: code ?? key, bubbles: true, cancelable: true }));
  });
}

function pressLetter(letter: string) {
  pressKey(letter, `Key${letter.toUpperCase()}`);
}

/** Shift+字母：浏览器给的 key 是大写。 */
function pressShiftLetter(letter: string) {
  act(() => {
    window.dispatchEvent(
      new KeyboardEvent("keydown", {
        key: letter.toUpperCase(),
        code: `Key${letter.toUpperCase()}`,
        shiftKey: true,
        bubbles: true,
        cancelable: true,
      })
    );
  });
}

/* ===== 图标工具栏 / 选项栏 / 颜色 / notice 的 DOM 取件 ===== */

function toolEls(): HTMLElement[] {
  const rail = document.body.querySelector<HTMLElement>('.le-rail-icons[aria-label="工具"]');
  if (!rail) throw new Error("工具栏 .le-rail-icons 未渲染");
  return Array.from(rail.querySelectorAll<HTMLElement>(".le-rail-tool"));
}

/** 当前高亮的工具（按工具名）。 */
function onToolNames(): string[] {
  return toolEls()
    .filter((b) => b.classList.contains("on"))
    .map((b) => b.getAttribute("aria-label") ?? "");
}

/** 选项栏模式开关里当前高亮的模式文字；单模式工具没有开关 = null。 */
function onModeLabel(): string | null {
  return document.body.querySelector(".le-options-bar .le-mode-switch .le-mode.on .le-mode-label")?.textContent ?? null;
}

function optLabel(label: string): HTMLLabelElement | null {
  const bar = document.body.querySelector<HTMLElement>(".le-options-bar");
  if (!bar) throw new Error("选项栏 .le-options-bar 未渲染");
  return (
    Array.from(bar.querySelectorAll<HTMLLabelElement>("label")).find(
      (l) => l.querySelector("span")?.textContent === label
    ) ?? null
  );
}

function noticeText(): string | null {
  return document.body.querySelector<HTMLElement>(".le-notice")?.textContent ?? null;
}

/** 复位到「选区 · 矩形」：工具与模式跨挂载记忆，交互用例动手前先按 m 归零（M 只属于矩形模式）。 */
function ensureSelect() {
  pressLetter("m");
}

describe("LayerEditor 键盘行为现状（锁形，为重构保驾驶）", () => {
  beforeEach(() => {
    vi.stubGlobal("IS_REACT_ACT_ENVIRONMENT", true);
    // fg/bg/笔刷大小/魔棒参数/调色板 localStorage 常驻：清空保每例从出厂默认出发
    window.localStorage.clear();
    host = document.createElement("div");
    document.body.appendChild(host);
    (Element.prototype as unknown as { scrollIntoView?: () => void }).scrollIntoView = vi.fn();
  });

  afterEach(() => {
    act(() => root?.unmount());
    root = null;
    host.remove();
    delete (Element.prototype as unknown as { scrollIntoView?: unknown }).scrollIntoView;
    vi.unstubAllGlobals();
  });

  // 必须排在本文件所有按键用例之前：lastEditorTool 模块级记忆，点过键后挂载初值不再是框选。
  it("挂载默认选中「选区 · 矩形」且唯一 .on（lastEditorTool 初值）", () => {
    mountEditor();
    expect(onToolNames()).toEqual(["选区"]);
    expect(onModeLabel()).toBe("矩形");
  });

  it("按 b / e / i / w 不再换工具（画笔/橡皮/取色/魔棒已从拆层工具集裁掉）", () => {
    mountEditor();
    ensureSelect();
    for (const k of ["b", "e", "i", "w", "B", "E", "I", "W"]) pressLetter(k);
    expect(onToolNames()).toEqual(["选区"]);
    expect(onModeLabel()).toBe("矩形");
  });

  it("按 g / u 不再换工具（油漆桶/渐变与形状已从拆层工具集裁掉）", () => {
    mountEditor();
    ensureSelect();
    for (const k of ["g", "u", "G", "U"]) pressLetter(k);
    expect(onToolNames()).toEqual(["选区"]);
    expect(onModeLabel()).toBe("矩形");
  });

  it("按 l 不再换工具（套索/多边形已裁）；Shift+M → 椭圆；按 m 回矩形", () => {
    mountEditor();
    ensureSelect();
    for (const k of ["l", "L"]) pressLetter(k);
    expect(onToolNames()).toEqual(["选区"]);
    expect(onModeLabel()).toBe("矩形");
    pressShiftLetter("m");
    expect(onModeLabel()).toBe("椭圆");
    pressShiftLetter("m");
    expect(onModeLabel()).toBe("矩形");
  });

  it("旧键位 n / p / r / s / k 不再换工具", () => {
    mountEditor();
    ensureSelect();
    for (const k of ["n", "p", "r", "s", "k"]) pressLetter(k);
    expect(onToolNames()).toEqual(["选区"]);
    expect(onModeLabel()).toBe("矩形");
  });

  it("Ctrl+T 不再切工具（变换工具已裁）", () => {
    mountEditor();
    ensureSelect();
    act(() => {
      window.dispatchEvent(
        new KeyboardEvent("keydown", { key: "t", code: "KeyT", ctrlKey: true, bubbles: true, cancelable: true })
      );
    });
    expect(onToolNames()).toEqual(["选区"]);
    expect(onModeLabel()).toBe("矩形");
  });

  it("按 t → 「文字」.on（单模式工具：模式开关不渲染）", () => {
    mountEditor();
    ensureSelect();
    pressLetter("t");
    expect(onToolNames()).toEqual(["文字"]);
    expect(onModeLabel()).toBeNull();
    ensureSelect();
  });

  it("按 m → 「选区」.on（从移动切回；工具集只剩三组）", () => {
    mountEditor();
    ensureSelect();
    pressLetter("v");
    expect(onToolNames()).toEqual(["移动"]);
    pressLetter("m");
    expect(onToolNames()).toEqual(["选区"]);
    expect(onModeLabel()).toBe("矩形");
  });

  it("按 v → 「移动」.on（唯一）", () => {
    mountEditor();
    ensureSelect();
    pressLetter("v");
    expect(onToolNames()).toEqual(["移动"]);
  });

  it("选项栏不再有画笔「大小」（绘图工具已删）", () => {
    mountEditor();
    ensureSelect();
    pressLetter("v");
    expect(onToolNames()).toEqual(["移动"]);
    expect(optLabel("大小")).toBeNull();
  });

  it("绘图类快捷键不再生效：[ ] 不改任何工具参数、X / D 不写颜色（颜色面板已删）", () => {
    mountEditor();
    ensureSelect();
    // 这些键按下不报错、也不改变当前工具
    for (const [k, code] of [["[", "BracketLeft"], ["]", "BracketRight"], ["x", "KeyX"], ["d", "KeyD"]] as const) {
      pressKey(k, code);
    }
    expect(onToolNames()).toEqual(["选区"]);
    expect(onModeLabel()).toBe("矩形");
  });

  it("按 I = 临时取色，不切常驻工具（rail 不动；可见效果在 LayerStage，已 mock，DOM 无其它可观察面）", () => {
    mountEditor();
    ensureSelect();
    pressLetter("i");
    expect(onToolNames()).toEqual(["选区"]);
    act(() => {
      window.dispatchEvent(new KeyboardEvent("keyup", { key: "i", bubbles: true }));
    });
    expect(onToolNames()).toEqual(["选区"]);
  });

  it("移动工具下方向键是微调：无选中层 → 不动 + notice「没有选中图层…」", () => {
    mountEditor();
    pressLetter("v");
    expect(onToolNames()).toEqual(["移动"]);
    pressKey("ArrowRight", "ArrowRight");
    expect(noticeText()).toBe("没有选中图层（右栏点一层），方向键不知道挪谁");
  });

  it("Delete/Backspace 无选区（emptyDoc 无层）→ notice「先在右栏选中一个图层」", () => {
    mountEditor();
    pressKey("Delete", "Delete");
    expect(noticeText()).toBe("先在右栏选中一个图层");
    pressKey("Backspace", "Backspace");
    expect(noticeText()).toBe("先在右栏选中一个图层");
  });

  it("焦点在输入框：字母不劫持（m 不换工具）；对照组同键发到 window 正常换工具", () => {
    mountEditor();
    ensureSelect();
    pressLetter("v");
    expect(onToolNames()).toEqual(["移动"]);
    // 造一个真实输入框并聚焦：处理器遇到 INPUT/TEXTAREA/contentEditable 会整体让路
    const input = document.createElement("input");
    document.body.appendChild(input);
    try {
      act(() => {
        input.focus();
      });
      act(() => {
        input.dispatchEvent(new KeyboardEvent("keydown", { key: "m", code: "KeyM", bubbles: true, cancelable: true }));
      });
      expect(onToolNames()).toEqual(["移动"]);
      // 对照组：同一个按键派发到 window（target=window，不算 typing）→ 正常换工具。
      // 证明上一条不是"事件没到达处理器"的假阴性，而是 typing 门主动放行。
      pressLetter("m");
      expect(onToolNames()).toEqual(["选区"]);
    } finally {
      input.remove();
    }
  });

  it("反斜杠按键 \\ 触发蒙版覆盖切换不报错", () => {
    mountEditor();
    pressKey("\\", "Backslash");
    // 不崩溃且事件正常消费
  });
});

/* ===== Esc 分支：拖动手势进行中先取消手势（useEditorKeyboard 直测，不经 LayerEditor） =====
 * LayerStage 已 mock 成 null，无法从 DOM 起一个指针手势，所以挂一个只调用 useEditorKeyboard 的
 * 薄壳组件，手势层的 cancelGesture 用 mock 替身控制「有没有手势在进行」。 */

type KbKeys = Parameters<typeof useEditorKeyboard>[0];

function KbHarness({ keys }: { keys: KbKeys }) {
  useEditorKeyboard(keys);
  return null;
}

function kbKeys(opts: {
  gestureActive: boolean;
  float?: boolean;
  selection?: boolean;
  /** 命令注册表（缺省空：只测状态机型按键） */
  commands?: CommandDef[];
  menuOpen?: boolean;
  tool?: EditorTool;
}) {
  const loop = {
    float: opts.float ? { dest: { x: 0, y: 0, w: 1, h: 1 } } : null,
    selection: opts.selection ? { kind: "rect", x: 0, y: 0, w: 1, h: 1 } : null,
    cancelFloat: vi.fn(),
    setSelection: vi.fn(),
    endDocGesture: vi.fn(),
    repaint: vi.fn(),
    // 移动工具方向键微调会碰到的几项（无选中层 → 走提示条分支）
    activeLayer: vi.fn(() => null),
  };
  return {
    engine: { loop },
    toolState: {
      tool: opts.tool ?? ("select" as const),
      setTool: vi.fn(),
      lastModes: {},
      setSpaceDown: vi.fn(),
    },
    grid: { grid: { enabled: false, cell: 1 } },
    session: {
      cancelGesture: vi.fn(() => opts.gestureActive),
    },
    drafts: {
      curveEditId: null,
      setCurveEditId: vi.fn(),
      setCurveHist: vi.fn(),
    },
    shell: {
      setNotice: vi.fn(),
      sizeDialog: null,
      resample: "nearest" as const,
      commands: opts.commands ?? [],
      menuOpen: opts.menuOpen ?? false,
    },
  };
}

describe("Esc 级联：手势 → 曲线 → 浮动块 → 选区（没有「关闭编辑器」这一级）", () => {
  let kbRoot: Root | null = null;
  let kbHost: HTMLDivElement;

  beforeEach(() => {
    vi.stubGlobal("IS_REACT_ACT_ENVIRONMENT", true);
    kbHost = document.createElement("div");
    document.body.appendChild(kbHost);
  });

  afterEach(() => {
    act(() => kbRoot?.unmount());
    kbRoot = null;
    kbHost.remove();
    vi.unstubAllGlobals();
  });

  function mountKb(keys: KbKeys) {
    act(() => {
      kbRoot = createRoot(kbHost);
      kbRoot.render(createElement(KbHarness, { keys }));
    });
  }

  function pressEsc() {
    act(() => {
      window.dispatchEvent(new KeyboardEvent("keydown", { key: "Escape", code: "Escape", bubbles: true, cancelable: true }));
    });
  }

  it("手势进行中按 Esc：cancelGesture 被调一次；不动浮动块与选区", () => {
    const keys = kbKeys({ gestureActive: true, float: true, selection: true });
    mountKb(keys as unknown as KbKeys);
    pressEsc();
    expect(keys.session.cancelGesture).toHaveBeenCalledTimes(1);
    expect(keys.engine.loop.cancelFloat).not.toHaveBeenCalled();
    expect(keys.engine.loop.setSelection).not.toHaveBeenCalled();
  });

  it("没有手势、没有浮动块/选区：Esc 什么也不做（不关编辑器——产品就是编辑器）", () => {
    const keys = kbKeys({ gestureActive: false });
    mountKb(keys as unknown as KbKeys);
    pressEsc();
    expect(keys.session.cancelGesture).toHaveBeenCalledTimes(1);
    expect(keys.engine.loop.cancelFloat).not.toHaveBeenCalled();
    expect(keys.engine.loop.setSelection).not.toHaveBeenCalled();
    expect(keys.engine.loop.endDocGesture).not.toHaveBeenCalled();
  });

  it("没有手势、有选区：按 Esc 清选区", () => {
    const keys = kbKeys({ gestureActive: false, selection: true });
    mountKb(keys as unknown as KbKeys);
    pressEsc();
    expect(keys.engine.loop.setSelection).toHaveBeenCalledWith(null);
  });
});

/* ===== 命令型快捷键走命令注册表（useEditorKeyboard 直测）=====
 * 撤销 / 全选 / 翻帧这类「一个命令一个键」不再在处理器里写死，统一经 findCommandForKey 分发。 */

function cmd(id: string, shortcut: string | string[], over: Partial<CommandDef> = {}): CommandDef {
  return { id, title: id, shortcut, run: vi.fn(), ...over };
}

/** 派发 keydown 并返回事件本身（查 defaultPrevented）。 */
function press(init: KeyboardEventInit): KeyboardEvent {
  const e = new KeyboardEvent("keydown", { bubbles: true, cancelable: true, ...init });
  act(() => {
    window.dispatchEvent(e);
  });
  return e;
}

describe("命令型快捷键：统一经命令注册表分发", () => {
  let kbRoot: Root | null = null;
  let kbHost: HTMLDivElement;

  beforeEach(() => {
    vi.stubGlobal("IS_REACT_ACT_ENVIRONMENT", true);
    kbHost = document.createElement("div");
    document.body.appendChild(kbHost);
  });

  afterEach(() => {
    act(() => kbRoot?.unmount());
    kbRoot = null;
    kbHost.remove();
    vi.unstubAllGlobals();
  });

  function mountKb(keys: KbKeys) {
    act(() => {
      kbRoot = createRoot(kbHost);
      kbRoot.render(createElement(KbHarness, { keys }));
    });
  }

  it("Ctrl+Z 命中 edit.undo：run 被调一次，按键被 preventDefault", () => {
    const undo = cmd("edit.undo", "Ctrl+Z");
    mountKb(kbKeys({ gestureActive: false, commands: [undo] }) as unknown as KbKeys);
    const e = press({ key: "z", code: "KeyZ", ctrlKey: true });
    expect(undo.run).toHaveBeenCalledTimes(1);
    expect(e.defaultPrevented).toBe(true);
  });

  it("Ctrl+Shift+Z（大写 Z）命中重做的第二个键位", () => {
    const redo = cmd("edit.redo", ["Ctrl+Y", "Ctrl+Shift+Z"]);
    mountKb(kbKeys({ gestureActive: false, commands: [redo] }) as unknown as KbKeys);
    press({ key: "Z", code: "KeyZ", ctrlKey: true, shiftKey: true });
    press({ key: "y", code: "KeyY", ctrlKey: true });
    expect(redo.run).toHaveBeenCalledTimes(2);
  });

  it("焦点在版面画布（json-canvas）上的 Ctrl+Z 也到达编辑器撤销（编辑器监听在 window 捕获阶段，先于任何元素处理器）", () => {
    const undo = cmd("edit.undo", "Ctrl+Z");
    mountKb(kbKeys({ gestureActive: false, commands: [undo] }) as unknown as KbKeys);
    const canvas = document.createElement("div");
    canvas.className = "json-canvas has-selection";
    canvas.tabIndex = 0;
    document.body.appendChild(canvas);
    try {
      act(() => {
        canvas.dispatchEvent(new KeyboardEvent("keydown", { key: "z", code: "KeyZ", ctrlKey: true, bubbles: true, cancelable: true }));
      });
      expect(undo.run).toHaveBeenCalledTimes(1);
    } finally {
      canvas.remove();
    }
  });

  it("页面有非空文本选区（选中的是对话文字）：Ctrl+C 不被编辑器拦截，run 不调、不 preventDefault", () => {
    const copy = cmd("edit.copy", "Ctrl+C");
    mountKb(kbKeys({ gestureActive: false, commands: [copy] }) as unknown as KbKeys);
    const p = document.createElement("p");
    p.textContent = "对话里的一段文字";
    document.body.appendChild(p);
    try {
      const range = document.createRange();
      range.selectNodeContents(p);
      window.getSelection()!.removeAllRanges();
      window.getSelection()!.addRange(range);
      const e = press({ key: "c", code: "KeyC", ctrlKey: true });
      expect(copy.run).not.toHaveBeenCalled();
      expect(e.defaultPrevented).toBe(false);
    } finally {
      window.getSelection()!.removeAllRanges();
      p.remove();
    }
  });

  it("命令不可用：按键仍被 preventDefault（不漏给浏览器），但 run 不调", () => {
    const ruler = cmd("view.ruler", "Ctrl+R", { enabled: false });
    mountKb(kbKeys({ gestureActive: false, commands: [ruler] }) as unknown as KbKeys);
    const e = press({ key: "r", code: "KeyR", ctrlKey: true });
    expect(e.defaultPrevented).toBe(true);
    expect(ruler.run).not.toHaveBeenCalled();
  });

  it("隐藏的命令不认键：不 preventDefault、不 run", () => {
    const next = cmd("app.arrowCommand", "ArrowRight", { hidden: true });
    mountKb(kbKeys({ gestureActive: false, commands: [next] }) as unknown as KbKeys);
    const e = press({ key: "ArrowRight", code: "ArrowRight" });
    expect(e.defaultPrevented).toBe(false);
    expect(next.run).not.toHaveBeenCalled();
  });

  it("移动工具下 ← → 是微调：命令分发排在微调分支之后，同键命令不触发", () => {
    const next = cmd("app.arrowCommand", "ArrowRight");
    const keys = kbKeys({ gestureActive: false, commands: [next], tool: "move" });
    mountKb(keys as unknown as KbKeys);
    press({ key: "ArrowRight", code: "ArrowRight" });
    expect(next.run).not.toHaveBeenCalled();
    expect(keys.shell.setNotice).toHaveBeenCalledWith("没有选中图层（右栏点一层），方向键不知道挪谁");
  });

  it("菜单展开期间：命令键不触发、工具字母键不换工具、按键不 preventDefault", () => {
    const undo = cmd("edit.undo", "Ctrl+Z");
    const keys = kbKeys({ gestureActive: false, commands: [undo], menuOpen: true });
    mountKb(keys as unknown as KbKeys);
    const ctrlZ = press({ key: "z", code: "KeyZ", ctrlKey: true });
    const letter = press({ key: "b", code: "KeyB" });
    expect(undo.run).not.toHaveBeenCalled();
    expect(ctrlZ.defaultPrevented).toBe(false);
    expect(keys.toolState.setTool).not.toHaveBeenCalled();
    expect(letter.defaultPrevented).toBe(false);
  });

  it("菜单展开期间 Esc 也不走编辑器的 Esc 级联（收菜单是菜单栏自己的事）", () => {
    const keys = kbKeys({ gestureActive: false, menuOpen: true });
    mountKb(keys as unknown as KbKeys);
    press({ key: "Escape", code: "Escape" });
    expect(keys.engine.loop.setSelection).not.toHaveBeenCalled();
    expect(keys.session.cancelGesture).not.toHaveBeenCalled();
  });

  it("菜单展开期间事件不冒泡给窗口级冒泡监听（画布层不会收到按键）", () => {
    const seen = vi.fn();
    // 捕获阶段的编辑器处理器先跑并 stopPropagation；用 document 上的冒泡监听当"画布层"
    document.addEventListener("keydown", seen);
    try {
      mountKb(kbKeys({ gestureActive: false, menuOpen: true }) as unknown as KbKeys);
      const e = new KeyboardEvent("keydown", { key: "z", code: "KeyZ", ctrlKey: true, bubbles: true, cancelable: true });
      act(() => {
        document.body.dispatchEvent(e);
      });
      expect(seen).not.toHaveBeenCalled();
    } finally {
      document.removeEventListener("keydown", seen);
    }
  });

  it("留在处理器里的状态机型按键不受命令表影响：命令表为空时字母键照常换工具", () => {
    const keys = kbKeys({ gestureActive: false });
    mountKb(keys as unknown as KbKeys);
    press({ key: "m", code: "KeyM" });
    expect(keys.toolState.setTool).toHaveBeenCalledWith("select");
  });
});
