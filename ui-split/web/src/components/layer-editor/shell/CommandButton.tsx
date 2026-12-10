import type { CommandDef } from "./contract";

/**
 * 命令的按钮入口（顶栏右端的 关闭 / 另存 / 保存、图层面板底部的图标条 等）：
 * 显隐、禁用、点击全部取自命令本身，自己不判任何条件——菜单项、快捷键和这个按钮读的是同一份登记。
 */
export function CommandButton({
  command,
  className,
  label,
  title,
}: {
  command: CommandDef;
  className?: string;
  /** 按钮上的文字；缺省用命令标题（例如保存中把「保存」换成「保存中…」，图标条用图标当文字） */
  label?: string;
  /** 悬停提示；缺省用命令的 hint（图标按钮没有文字，调用方用「标题 + 说明」顶上） */
  title?: string;
}) {
  if (command.hidden === true) return null;
  return (
    <button
      type="button"
      className={className}
      data-command-id={command.id}
      // 勾选型命令（锁定…）按下去的样子由 aria-pressed 驱动样式
      aria-pressed={command.checked}
      disabled={command.enabled === false}
      title={title ?? command.hint}
      onClick={() => command.run()}
    >
      {label ?? command.title}
    </button>
  );
}
