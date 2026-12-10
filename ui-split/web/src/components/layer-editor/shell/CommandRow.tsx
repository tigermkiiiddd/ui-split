import type { CommandDef } from "./contract";
import { formatShortcut } from "./commands";

export interface CommandRowProps {
  command: CommandDef;
  onRun: (command: CommandDef) => void;
  onHover?: () => void;
}

/**
 * 弹出菜单里的一行命令：勾选标记、色块、标题、快捷键。顶栏下拉菜单（MenuBar）与右键菜单（CommandMenu）
 * 共用——两处的菜单项长得一样、可用/置灰/勾选的判据都取自命令，不各画一份。
 */
export function CommandRow({ command, onRun, onHover }: CommandRowProps) {
  const { checked } = command;
  const isCheckbox = checked !== undefined;
  const isChecked = checked === true;
  return (
    <button
      type="button"
      className={isChecked ? "le-menu-item checked" : "le-menu-item"}
      role={isCheckbox ? "menuitemcheckbox" : "menuitem"}
      aria-checked={isCheckbox ? checked : undefined}
      data-command-id={command.id}
      disabled={command.enabled === false}
      title={command.hint || undefined}
      onMouseEnter={onHover}
      onClick={() => onRun(command)}
    >
      <span className="le-menu-check">{isChecked ? "✓" : ""}</span>
      {/* 色块列始终占位，保证没有色块的行文字仍与有色块的行对齐 */}
      <span className="le-menu-swatch-slot">
        {command.swatch !== undefined && <span className="le-menu-swatch" style={{ background: command.swatch }} />}
      </span>
      <span className="le-menu-label">{command.title}</span>
      <span className="le-menu-shortcut">{formatShortcut(command.shortcut)}</span>
    </button>
  );
}
