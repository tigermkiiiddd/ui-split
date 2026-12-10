import { useEffect, useRef, useState, type PointerEvent as ReactPointerEvent } from "react";
import { useMessages } from "../../../i18n/useMessages";
import type { CommandDef, PanelDef } from "./contract";
import {
  isPanelCollapsed,
  loadDockState,
  resizeDock,
  saveDockState,
  togglePanel,
  toggleDockHidden,
  type DockState,
} from "./panelDockState";

/**
 * 面板坞：图层编辑器右侧的面板容器。自上而下堆叠可折叠面板（属性 / 颜色 / 参考图 / 图层等，可各自折叠），
 * 整列可拖左边缘调宽、可一键收成窄条。不认识任何具体面板，内容全部来自 panels；
 * 顺序由调用方按 order 排好。commands 是合并后的完整命令表，原样递给每个面板的 render。
 */
export function PanelDock({
  panels,
  commands,
}: {
  panels: PanelDef[];
  commands: CommandDef[];
}) {
  const m = useMessages().layerEditor;
  const [state, setState] = useState<DockState>(() => loadDockState());
  /** 拖拽中记录：指针起点 X 与起始宽度；非拖拽时为 null。 */
  const dragRef = useRef<{ x: number; width: number } | null>(null);
  /** 独占面板（见 PanelDef.exclusive）：有就整列只放它。 */
  const exclusive = panels.find((p) => p.exclusive === true) ?? null;

  // 每次状态变化都落盘（拖动中也写，代价是一次 localStorage 写入，换来松手即保存、无遗漏）。
  useEffect(() => {
    saveDockState(state);
  }, [state]);

  if (panels.length === 0) return null;

  const onResizeDown = (e: ReactPointerEvent<HTMLDivElement>) => {
    dragRef.current = { x: e.clientX, width: state.width };
    try {
      e.currentTarget.setPointerCapture(e.pointerId);
    } catch {
      /* 测试环境或旧浏览器可能不支持：拖拽仍可用，只是指针离开条子时可能丢失 */
    }
  };

  const onResizeMove = (e: ReactPointerEvent<HTMLDivElement>) => {
    const drag = dragRef.current;
    if (!drag) return;
    const dx = e.clientX - drag.x;
    setState((s) => resizeDock(s, drag.width, dx));
  };

  const onResizeEnd = (e: ReactPointerEvent<HTMLDivElement>) => {
    dragRef.current = null;
    try {
      e.currentTarget.releasePointerCapture(e.pointerId);
    } catch {
      /* 同上：捕获本就没建立成功时释放会抛，忽略 */
    }
  };

  // 主坞贴右边缘：箭头指示点击后的动作方向——展开时点「»」收起（内容向右收），
  // 收起时点「«」展开（内容向左铺出）。
  return (
    <aside
      className={["le-dock", state.hidden && "hidden"].filter(Boolean).join(" ")}
      style={state.hidden ? undefined : { width: state.width }}
    >
      {!state.hidden && (
        <div
          className="le-dock-resize"
          onPointerDown={onResizeDown}
          onPointerMove={onResizeMove}
          onPointerUp={onResizeEnd}
          onPointerCancel={onResizeEnd}
        />
      )}
      <div className="le-dock-bar">
        <button
          type="button"
          className="le-dock-toggle"
          aria-expanded={!state.hidden}
          title={state.hidden ? m.panelDock.expand : m.panelDock.collapse}
          onClick={() => setState((s) => toggleDockHidden(s))}
        >
          {state.hidden ? "«" : "»"}
        </button>
      </div>
      {!state.hidden && exclusive && (
        <section key={exclusive.id} className="le-dock-panel grow exclusive" data-panel-id={exclusive.id}>
          <div className="le-dock-panel-body">{exclusive.render({ commands })}</div>
        </section>
      )}
      {!state.hidden &&
        !exclusive &&
        panels.map((panel) => {
          const collapsed = isPanelCollapsed(state, panel);
          const cls = ["le-dock-panel", panel.grow === true && !collapsed && "grow", collapsed && "collapsed"]
            .filter(Boolean)
            .join(" ");
          return (
            <section key={panel.id} className={cls} data-panel-id={panel.id}>
              <button
                type="button"
                className="le-dock-panel-head"
                aria-expanded={!collapsed}
                onClick={() => setState((s) => togglePanel(s, panel))}
              >
                <span className="le-dock-caret">{collapsed ? "▸" : "▾"}</span>
                <span className="le-dock-panel-title">{panel.title}</span>
              </button>
              {!collapsed && <div className="le-dock-panel-body">{panel.render({ commands })}</div>}
            </section>
          );
        })}
    </aside>
  );
}
