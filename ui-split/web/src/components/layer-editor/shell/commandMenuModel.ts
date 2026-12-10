import type { CommandDef } from "./contract";

/** 右键菜单的一项：一条命令，或一条分隔线。 */
export type CommandMenuItem = CommandDef | "separator";

/**
 * 整理菜单项：隐藏的命令不出现；分隔线只在两侧都有命令时保留
 * （开头、结尾、连续的分隔线一律丢掉——命令因类型不适用被隐藏后，不能剩下孤零零的线）。
 */
export function visibleMenuItems(items: readonly CommandMenuItem[]): CommandMenuItem[] {
  const out: CommandMenuItem[] = [];
  for (const item of items) {
    if (item === "separator") {
      if (out.length > 0 && out[out.length - 1] !== "separator") out.push(item);
      continue;
    }
    if (item.hidden === true) continue;
    out.push(item);
  }
  if (out[out.length - 1] === "separator") out.pop();
  return out;
}

/**
 * 把弹出位置收回视口：菜单右/下沿越界就往回收，保证整个菜单在视口内；
 * 菜单比视口还大时贴左上角（宁可截掉下半，也不让入口落到屏幕外）。
 */
export function clampToViewport(
  pos: { x: number; y: number },
  size: { w: number; h: number },
  view: { w: number; h: number }
): { x: number; y: number } {
  const x = Math.max(0, Math.min(pos.x, view.w - size.w));
  const y = Math.max(0, Math.min(pos.y, view.h - size.h));
  return { x, y };
}
