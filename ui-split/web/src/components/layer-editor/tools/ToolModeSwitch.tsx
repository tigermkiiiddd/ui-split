import { fmt } from "../../../i18n/format";
import { useMessages } from "../../../i18n/useMessages";
import type { ToolGroup, ToolModeId } from "./toolGroups";

/**
 * 选项栏里的模式开关（.le-mode-switch）：列出某工具的全部模式，当前模式高亮。
 * 只有一个模式的工具不需要切换，返回 null。纯展示组件，点击只回调 onPickMode。
 */
export function ToolModeSwitch({
  group,
  activeMode,
  onPickMode,
}: {
  group: ToolGroup;
  activeMode: ToolModeId;
  onPickMode: (mode: ToolModeId) => void;
}) {
  const m = useMessages().layerEditor;
  if (group.modes.length <= 1) return null;
  return (
    <div className="le-mode-switch" role="radiogroup" aria-label={fmt(m.toolRail.modesOf, { name: group.title })}>
      {group.modes.map((m) => {
        const on = m.id === activeMode;
        return (
          <button
            key={m.id}
            type="button"
            role="radio"
            className={`le-mode${on ? " on" : ""}`}
            data-mode-id={m.id}
            aria-checked={on ? "true" : "false"}
            title={m.key ? `${m.title}（${m.key}）` : m.title}
            onClick={() => onPickMode(m.id)}
          >
            <span className="le-mode-icon" aria-hidden>
              {m.icon}
            </span>
            <span className="le-mode-label">{m.title}</span>
          </button>
        );
      })}
    </div>
  );
}
