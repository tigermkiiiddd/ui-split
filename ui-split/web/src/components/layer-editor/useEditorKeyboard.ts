import { useEffect, type Dispatch, type SetStateAction } from "react";
import { updateLayer } from "../../image/layerDoc";
import { textLayerShiftPatch } from "../../image/textEffects";
import type { PixelGrid } from "../../image/pencil";
import type { ResampleMode } from "../../image/resample";
import type { EditorLoop, EditorTool } from "./useEditorLoop";
import { findCommandForKey } from "./shell/commands";
import type { CommandDef } from "./shell/contract";
import { fmt, msg } from "../../i18n/messages";
import { modeForKey, type LastModes } from "./tools/toolGroups";

/**
 * LayerEditor 的 window keydown 处理器（容器组合器——见 docs/specs/2026-10-25-layer-editor-container-refactor.md 刀②）。
 *
 * **命令型快捷键不在这里写**：撤销/重做/剪贴板/全选/取消选择/清除/标尺/参考线/网格/翻帧/蒙版覆盖层
 * 都是登记在命令注册表里的命令（plugins/*），这里只做一次统一分发（`findCommandForKey`）——
 * 菜单点击与按键走同一条 `run`，可用条件只在命令上判一遍。命令不可用时按键照样被吞（不漏给浏览器，
 * 例如 Ctrl+R 刷新页面）。菜单展开期间编辑器不响应任何键（Esc 由菜单栏自己收）。
 *
 * 留在这里的是**状态机型**按键，它们依赖当前的手势/草稿/工具态，不是「一个命令一个键」：
 * 尺寸对话框拦截、输入框放行、空格平移、Esc/Enter 级联、移动工具方向键微调、工具切换字母键。
 *
 * 依赖数组就是行为：漏一项 = 闭包旧值，多项 = 多余重挂。`commands` 与 `loop` 每渲染都是新对象，
 * effect 因此每渲染重挂，处理器里读到的永远是与当前渲染一致的命令（enabled/run 都是新的）。
 * `editorKeyboard.test.ts` 的键位用例是本 hook 的安全网。
 *
 * 已记录怪癖（不修，改属行为变更）：
 * - 处理器还引用了一批**不在依赖数组里的值**（`cancelGesture` 与各 setState）——它们每渲染重建，
 *   但 effect 的重跑依赖 `loop`（每渲染新建），所以闭包拿到的就是当次渲染的版本。
 * - 字母换工具分支没有 `e.preventDefault()`（其余分支都有）——现状如此。
 *
 * 工具字母键的键位表单源在 `tools/toolGroups.ts`（Photoshop 键位）：字母 = 回到该工具上次用的模式，
 * Shift+字母 = 在共用这个字母的模式间轮换。工具集只保留 移动(V) / 选区(M) / 文字(T)；
 * 绘图与变换类工具的键（B/E/I/G/U/L/W/N/P/R/S/K、Ctrl+T）不再绑定任何动作。
 */
/** 焦点在文本输入里（INPUT / TEXTAREA / contentEditable）：键盘归输入框，编辑器整体让路。 */
export function isTypingTarget(t: HTMLElement | null): boolean {
  return !!t && (t.tagName === "INPUT" || t.tagName === "TEXTAREA" || t.isContentEditable);
}

/** 页面上有非空文本选区（选中的是 Agent 对话等面板的文字；画布不产生 DOM 文本选区）。 */
export function hasTextSelection(): boolean {
  const sel = window.getSelection();
  return !!sel && sel.toString().length > 0;
}

export function useEditorKeyboard(keys: {
  /** 引擎：文档/选区/浮动块（loop） */
  engine: {
    loop: EditorLoop;
  };
  /** 当前工具态：常驻工具 / 换工具 / 空格平移 */
  toolState: {
    tool: EditorTool;
    setTool: (t: EditorTool) => void;
    /** 各工具上次用的模式（字母键回到它） */
    lastModes: LastModes;
    setSpaceDown: Dispatch<SetStateAction<boolean>>;
  };
  /** 网格吸附：格距与开关（方向键微调的步长） */
  grid: {
    grid: PixelGrid;
  };
  /** 画布会话态：拖动手势取消 */
  session: {
    /** Esc：放弃进行中的拖动手势（有手势 = 还原并返回 true；无手势 = false） */
    cancelGesture: () => boolean;
  };
  /** 画布草稿态：曲线编辑器开态 */
  drafts: {
    curveEditId: string | null;
    setCurveEditId: Dispatch<SetStateAction<string | null>>;
    setCurveHist: Dispatch<SetStateAction<Uint32Array | null>>;
  };
  /**
   * 容器通道：提示条 / 尺寸对话框开态（开着时键盘让路）/ 浮动块落定的重采样模式，
   * 以及命令注册表（合并后的全部命令）与「菜单是否展开」。
   */
  shell: {
    setNotice: Dispatch<SetStateAction<string | null>>;
    sizeDialog: "canvas" | "image" | null;
    resample: ResampleMode;
    commands: CommandDef[];
    menuOpen: boolean;
  };
}): void {
  const {
    engine: { loop },
    toolState: { tool, setTool, lastModes, setSpaceDown },
    grid: { grid },
    session: { cancelGesture },
    drafts: { curveEditId, setCurveEditId, setCurveHist },
    shell: { setNotice, sizeDialog, resample, commands, menuOpen },
  } = keys;

  useEffect(() => {
    /**
     * **捕获阶段**监听 + 拦下事件，是全屏模态必须做的事（剪辑台 `useComposeShortcuts` 同款做法）。
     *
     * 为什么：画布层的快捷键处理器也挂在 window 上（冒泡阶段），它不知道有模态开着——
     * 于是同一个 Ctrl+Z 会**两边都跑**：编辑器撤一步、画布也撤一步（撤的是画布文档，
     * 屏幕上看不出来却真被改了）；Ctrl+V 更糟，画布那边会往画布上贴节点。
     * 在捕获阶段 stopPropagation，画布层（冒泡）就收不到，模态内独占按键。
     *
     * 例外：焦点在输入框里时**不拦**（图层名 / 画布尺寸 / 不透明度），
     * 让输入框自己处理原生撤销、复制、全选，符合文本编辑直觉。
     */
    const onKey = (e: KeyboardEvent) => {
      const t = e.target as HTMLElement | null;
      // 画布大小对话框开着：编辑器快捷键全部让路；焦点在对话框里的按键放行给它（它自己收 Esc/Enter 并截断），
      // 其余按键照旧截住，不许漏到画布层的窗口级监听
      if (sizeDialog !== null) {
        if (!t?.closest?.(".le-size-modal")) e.stopPropagation();
        return;
      }
      const typing = isTypingTarget(t);
      if (e.code === "Space" && !typing) setSpaceDown(true);
      if (typing) return;
      // 有文本选区时剪贴板/全选/撤销键归浏览器原生处理（Ctrl+C 复制对话里选中的字），不拦不消费
      if ((e.ctrlKey || e.metaKey) && /^[cxvaz]$/i.test(e.key) && hasTextSelection()) return;

      // 模态独占：不让画布层收到任何按键（它看不到模态，处理了就是背地里改画布）
      e.stopPropagation();
      // 菜单展开期间编辑器不响应任何键（Esc 由菜单栏自己的监听收起菜单）
      if (menuOpen) return;

      const mod = e.ctrlKey || e.metaKey;
      const key = e.key.toLowerCase();

      if (e.key === "Escape") {
        e.preventDefault();
        // 拖动手势进行中 = Esc 先放弃这次拖动（还原到按下之前），不落到后面的取消选区/取消浮动块
        if (cancelGesture()) return;
        // 曲线编辑器开着 = Esc 先关它（收一条 doc 撤销），不落到画布的取消选区
        if (curveEditId) {
          setCurveEditId(null);
          setCurveHist(null);
          loop.endDocGesture();
          return;
        }
        // 没有「关闭编辑器」这一级：产品就是编辑器（2026-11-29 删除壳层），关掉无处可去。
        if (loop.float) loop.cancelFloat();
        else if (loop.selection) loop.setSelection(null);
        return;
      }
      if (e.key === "Enter" && loop.float) {
        e.preventDefault();
        loop.commitFloat(resample);
        return;
      }
      // 移动工具 + 方向键 = 微调（PS 同款）：网格吸附开 = 一次一格，关 = 1 画布像素。
      // 目标：浮动块优先（还没落定的那块像素），否则选中层；长按连发 = 连续微调。
      if (
        !mod &&
        tool === "move" &&
        (e.key === "ArrowLeft" || e.key === "ArrowRight" || e.key === "ArrowUp" || e.key === "ArrowDown")
      ) {
        e.preventDefault();
        const step = grid.enabled && grid.cell >= 1 ? Math.max(1, Math.round(grid.cell)) : 1;
        const dx = e.key === "ArrowLeft" ? -step : e.key === "ArrowRight" ? step : 0;
        const dy = e.key === "ArrowUp" ? -step : e.key === "ArrowDown" ? step : 0;
        if (loop.float) {
          loop.setFloatDest({ ...loop.float.dest, x: loop.float.dest.x + dx, y: loop.float.dest.y + dy });
          return;
        }
        const layer = loop.activeLayer();
        if (!layer) {
          setNotice(msg().layerEditor.keyboard.noLayerSelected);
          return;
        }
        if (layer.locked) {
          setNotice(fmt(msg().layerEditor.keyboard.layerLocked, { name: layer.name }));
          return;
        }
        loop.beginDocGesture();
        // 文字层的文本框随层同步平移（与拖动同一规则，见 textLayerShiftPatch）
        loop.applyDoc((d) => updateLayer(d, layer.id, { x: layer.x + dx, y: layer.y + dy, ...textLayerShiftPatch(layer, dx, dy) }));
        loop.endDocGesture();
        return;
      }
      // 命令型快捷键统一分发（撤销/重做/剪贴板/全选/清除/标尺/翻帧…，见文件头）。
      // 放在移动工具方向键微调之后：移动工具下 ←/→ 是微调不是翻帧。
      // 不可用的命令也吞掉按键（Ctrl+R 不能漏给浏览器刷新页面）。
      const hit = findCommandForKey(commands, e);
      if (hit) {
        // Ctrl+V 不在这里 preventDefault、也不走命令：必须让浏览器派发 paste 事件，
        // 由 LayerEditor 的 paste 监听从 clipboardData 取图（见 pasteImage.ts）。
        if (hit.command.id === "edit.paste") return;
        e.preventDefault();
        if (hit.runnable) hit.command.run();
        return;
      }
      if (!mod && !e.altKey && key.length === 1) {
        const mode = modeForKey(key, { active: tool, last: lastModes, cycle: e.shiftKey });
        if (mode !== undefined) {
          setTool(mode);
          return;
        }
      }
    };
    // 窗口失焦（keyup 收不到）也解除空格平移，别让画布卡在平移模式
    const onBlur = () => setSpaceDown(false);
    window.addEventListener("keydown", onKey, true);
    window.addEventListener("blur", onBlur);
    return () => {
      window.removeEventListener("keydown", onKey, true);
      window.removeEventListener("blur", onBlur);
    };
    // grid/tool 进依赖：处理器里读它们（方向键步长、工具字母表），少了就是过期闭包。
    // curveEditId 同理（Esc 关曲线编辑器要读到最新状态）。
    // commands/menuOpen：命令分发读最新的 enabled/run，菜单展开态决定整体让路。
  }, [loop, tool, lastModes, grid, curveEditId, resample, sizeDialog, commands, menuOpen]);
}
