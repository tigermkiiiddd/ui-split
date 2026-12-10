import { useEffect, useRef, useState } from "react";
import { fmt } from "../../../i18n/format";
import { useMessages } from "../../../i18n/useMessages";
import { groupTooltip, type ToolGroup, type ToolModeId } from "./toolGroups";

/** 按住多久算长按（毫秒）：短于它松手 = 普通点击。 */
export const TOOL_LONG_PRESS_MS = 350;

/**
 * 左列图标工具栏（.le-rail-icons）：每个工具一颗图标按钮，悬停显示名称与快捷键。
 * 被选中的工具显示「当前模式」的图标；多模式工具右下角有一个小三角，提示里面还有模式。
 *
 * 多模式工具的备选模式（Photoshop 同款）：**按住不放**或**右键**弹出该工具的模式列表，点一项切过去。
 * 单击仍是「切到该工具上次用的模式」。弹出列表的开合是本组件自己的视图态；
 * 模式决定与切换交给调用方（onPickGroup / onPickMode）。弹出期间经 onFlyoutChange 通知容器让快捷键让路
 * （Esc 只收起列表，不该顺手关掉编辑器）。
 */
export function ToolGroupRail({
  groups,
  activeMode,
  onPickGroup,
  onPickMode,
  onFlyoutChange,
}: {
  groups: readonly ToolGroup[];
  /** 当前模式 */
  activeMode: ToolModeId;
  /** 点某个工具：调用方负责决定切到它的哪个模式 */
  onPickGroup: (group: ToolGroup) => void;
  /** 在弹出的模式列表里点了某个模式 */
  onPickMode: (mode: ToolModeId) => void;
  /** 模式列表开 / 关 */
  onFlyoutChange?: (open: boolean) => void;
}) {
  const m = useMessages().layerEditor;
  const [openId, setOpenId] = useState<string | null>(null);
  const navRef = useRef<HTMLElement>(null);
  /** 长按计时器；松手 / 移出按钮时取消 */
  const pressTimer = useRef<number | null>(null);
  /** 长按已经弹出列表：紧跟着的那次 click 不再当普通点击处理 */
  const swallowClick = useRef(false);

  const clearPress = () => {
    if (pressTimer.current !== null) {
      window.clearTimeout(pressTimer.current);
      pressTimer.current = null;
    }
  };
  useEffect(() => clearPress, []);

  // 开合变化通知容器（只在真的变了时通知；卸载时若还开着补一次关）
  const notify = useRef(onFlyoutChange);
  notify.current = onFlyoutChange;
  const isOpen = openId !== null;
  useEffect(() => {
    notify.current?.(isOpen);
    return () => {
      if (isOpen) notify.current?.(false);
    };
  }, [isOpen]);

  // 开着时：点列表以外的任何地方、按 Esc 都收起
  useEffect(() => {
    if (!isOpen) return;
    const onDown = (e: PointerEvent) => {
      const t = e.target as Node | null;
      if (t && navRef.current?.querySelector(".le-rail-flyout")?.contains(t)) return;
      setOpenId(null);
    };
    const onKey = (e: KeyboardEvent) => {
      if (e.key === "Escape") {
        e.preventDefault();
        setOpenId(null);
      }
    };
    window.addEventListener("pointerdown", onDown, true);
    window.addEventListener("keydown", onKey, true);
    return () => {
      window.removeEventListener("pointerdown", onDown, true);
      window.removeEventListener("keydown", onKey, true);
    };
  }, [isOpen]);

  return (
    <nav ref={navRef} className="le-rail-icons" aria-label={m.toolRail.ariaLabel}>
      {groups.map((g) => {
        const activeHere = g.modes.find((m) => m.id === activeMode);
        const multi = g.modes.length > 1;
        return (
          <div key={g.id} className="le-rail-slot">
            <button
              type="button"
              className={`le-rail-tool${activeHere ? " on" : ""}`}
              data-group-id={g.id}
              title={multi ? `${groupTooltip(g)}\n${m.toolRail.pickHint}` : groupTooltip(g)}
              aria-label={g.title}
              aria-pressed={activeHere ? "true" : "false"}
              aria-haspopup={multi ? "menu" : undefined}
              aria-expanded={multi ? (openId === g.id ? "true" : "false") : undefined}
              onPointerDown={(e) => {
                if (!multi || e.button !== 0) return;
                clearPress();
                pressTimer.current = window.setTimeout(() => {
                  pressTimer.current = null;
                  swallowClick.current = true;
                  setOpenId(g.id);
                }, TOOL_LONG_PRESS_MS);
              }}
              onPointerUp={clearPress}
              onPointerLeave={clearPress}
              onContextMenu={(e) => {
                e.preventDefault();
                clearPress();
                if (multi) setOpenId(g.id);
              }}
              onClick={() => {
                if (swallowClick.current) {
                  swallowClick.current = false;
                  return;
                }
                onPickGroup(g);
              }}
            >
              <span className="le-rail-icon" aria-hidden>
                {activeHere ? activeHere.icon : g.icon}
              </span>
              {multi && <span className="le-rail-more" aria-hidden />}
            </button>
            {multi && openId === g.id && (
              <div className="le-rail-flyout" role="menu" aria-label={fmt(m.toolRail.modesOf, { name: g.title })}>
                {g.modes.map((m) => (
                  <button
                    key={m.id}
                    type="button"
                    role="menuitemradio"
                    aria-checked={m.id === activeMode ? "true" : "false"}
                    className={`le-rail-flyout-item${m.id === activeMode ? " on" : ""}`}
                    data-mode-id={m.id}
                    onClick={() => {
                      setOpenId(null);
                      onPickMode(m.id);
                    }}
                  >
                    <span className="le-rail-flyout-icon" aria-hidden>
                      {m.icon}
                    </span>
                    <span className="le-rail-flyout-title">{m.title}</span>
                    {m.key && <span className="le-rail-flyout-key">{m.key}</span>}
                  </button>
                ))}
              </div>
            )}
          </div>
        );
      })}
    </nav>
  );
}
