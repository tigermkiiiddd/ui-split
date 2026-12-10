import type { CanvasOverlayDef, CommandDef, CommandMenuSlot, MenuId, PanelDef, PluginContribution } from "./contract";
import { msg } from "../../../i18n/messages";

/* 命令注册表：合并插件登记、排成菜单树、按键找命令、格式化快捷键文字。纯函数，不碰 DOM。 */

/** 顶栏下拉菜单的固定顺序与标题（单源）。标题是 getter，取用时才按当前语言求值。 */
export const MENUS: readonly { id: MenuId; readonly title: string }[] = [
  { id: "ai", get title() { return msg().layerEditor.menus.ai; } },
  { id: "edit", get title() { return msg().layerEditor.menus.edit; } },
  { id: "image", get title() { return msg().layerEditor.menus.image; } },
  { id: "layer", get title() { return msg().layerEditor.menus.layer; } },
  { id: "select", get title() { return msg().layerEditor.menus.select; } },
  { id: "view", get title() { return msg().layerEditor.menus.view; } },
  { id: "window", get title() { return msg().layerEditor.menus.window; } },
];

/** 菜单里的一行。子菜单里只会有 command 与 separator，不会再嵌套 submenu。 */
export type MenuEntry =
  | { kind: "command"; command: CommandDef }
  | { kind: "separator" }
  | { kind: "submenu"; title: string; entries: MenuEntry[] };

export interface MenuModel {
  id: MenuId;
  title: string;
  entries: MenuEntry[];
}

/** 合并各插件的登记内容。命令保持登记顺序；面板按 order 升序（order 相同保持登记顺序）；叠加层保持登记顺序。 */
export function mergeContributions(list: PluginContribution[]): {
  commands: CommandDef[];
  panels: PanelDef[];
  overlays: CanvasOverlayDef[];
} {
  const commands: CommandDef[] = [];
  const panels: PanelDef[] = [];
  const overlays: CanvasOverlayDef[] = [];
  const seenCommands = new Set<string>();
  const seenPanels = new Set<string>();
  const seenOverlays = new Set<string>();
  for (const part of list) {
    for (const command of part.commands ?? []) {
      if (seenCommands.has(command.id)) throw new Error(`命令 id 重复：${command.id}`); // i18n-exempt: 装配期断言，仅开发者看到
      seenCommands.add(command.id);
      commands.push(command);
    }
    for (const panel of part.panels ?? []) {
      if (seenPanels.has(panel.id)) throw new Error(`面板 id 重复：${panel.id}`); // i18n-exempt: 装配期断言，仅开发者看到
      seenPanels.add(panel.id);
      panels.push(panel);
    }
    for (const overlay of part.overlays ?? []) {
      if (seenOverlays.has(overlay.id)) throw new Error(`叠加层 id 重复：${overlay.id}`); // i18n-exempt: 装配期断言，仅开发者看到
      seenOverlays.add(overlay.id);
      overlays.push(overlay);
    }
  }
  // Array.prototype.sort 稳定，同 order 保持登记顺序
  panels.sort((a, b) => a.order - b.order);
  return { commands, panels, overlays };
}

/** 按 id 取命令（顶栏右端按钮这类「同一命令的另一个入口」用）；取不到是装配错误，直接抛出。 */
export function requireCommand(commands: CommandDef[], id: string): CommandDef {
  const command = commands.find((c) => c.id === id);
  if (command === undefined) throw new Error(`命令未登记：${id}`); // i18n-exempt: 装配期断言，仅开发者看到
  return command;
}

/** 参与排菜单的一条命令，附带登记序号作为最后的排序依据。 */
interface MenuItem {
  command: CommandDef;
  slot: CommandMenuSlot;
  seq: number;
}

/** 把组内已排好序的命令排成菜单行：同标题子菜单合并成一条，放在其最靠前成员的位置。 */
function groupRows(items: MenuItem[]): MenuEntry[] {
  const rows: MenuEntry[] = [];
  const submenus = new Map<string, Extract<MenuEntry, { kind: "submenu" }>>();
  for (const { command, slot } of items) {
    if (slot.submenu === undefined) {
      rows.push({ kind: "command", command });
      continue;
    }
    let sub = submenus.get(slot.submenu);
    if (sub === undefined) {
      sub = { kind: "submenu", title: slot.submenu, entries: [] };
      submenus.set(slot.submenu, sub);
      rows.push(sub);
    }
    sub.entries.push({ kind: "command", command });
  }
  return rows;
}

/** 已按 group 升序排好的命令，按组切开、组间插一条分隔线（只在两组都有可见命令时插）。 */
function layoutEntries(items: MenuItem[]): MenuEntry[] {
  const entries: MenuEntry[] = [];
  let prevGroup: number | undefined;
  let start = 0;
  while (start < items.length) {
    const group = items[start].slot.group;
    let end = start;
    while (end < items.length && items[end].slot.group === group) end++;
    if (prevGroup !== undefined) entries.push({ kind: "separator" });
    entries.push(...groupRows(items.slice(start, end)));
    prevGroup = group;
    start = end;
  }
  return entries;
}

/** 把命令排成各菜单的树。 */
export function buildMenus(commands: CommandDef[]): MenuModel[] {
  const items: MenuItem[] = [];
  commands.forEach((command, seq) => {
    if (command.menu !== undefined && command.hidden !== true) {
      items.push({ command, slot: command.menu, seq });
    }
  });
  const menus: MenuModel[] = [];
  for (const { id, title } of MENUS) {
    const menuItems = items
      .filter((item) => item.slot.id === id)
      .sort((a, b) => a.slot.group - b.slot.group || a.slot.order - b.slot.order || a.seq - b.seq);
    if (menuItems.length === 0) continue;
    menus.push({ id, title, entries: layoutEntries(menuItems) });
  }
  return menus;
}

export interface ParsedShortcut {
  ctrl: boolean;
  shift: boolean;
  alt: boolean;
  /** 规范化为小写 */
  key: string;
}

/** 把 "Ctrl+Shift+Z" 这类字符串拆成修饰键列表与键名；键本身是加号时（"+"、"Ctrl++"）特殊处理。 */
function splitShortcut(shortcut: string): { mods: string[]; key: string } {
  if (shortcut === "+") return { mods: [], key: "+" };
  if (shortcut.endsWith("++")) {
    const head = shortcut.slice(0, -2);
    return { mods: head === "" ? [] : head.split("+"), key: "+" };
  }
  const parts = shortcut.split("+");
  return { mods: parts.slice(0, -1), key: parts[parts.length - 1] };
}

export function parseShortcut(shortcut: string): ParsedShortcut {
  if (shortcut === "") throw new Error("快捷键不能为空"); // i18n-exempt: 快捷键登记写法错误，仅开发者看到
  const { mods, key } = splitShortcut(shortcut);
  if (key === "") throw new Error(`快捷键缺少键名：「${shortcut}」`); // i18n-exempt: 快捷键登记写法错误，仅开发者看到
  const parsed: ParsedShortcut = { ctrl: false, shift: false, alt: false, key: key.toLowerCase() };
  for (const mod of mods) {
    switch (mod.toLowerCase()) {
      case "ctrl":
        parsed.ctrl = true;
        break;
      case "shift":
        parsed.shift = true;
        break;
      case "alt":
        parsed.alt = true;
        break;
      default:
        throw new Error(`快捷键「${shortcut}」含未知修饰键「${mod}」`); // i18n-exempt: 快捷键登记写法错误，仅开发者看到
    }
  }
  return parsed;
}

/** 键盘事件里用到的那几个字段（方便测试时直接传普通对象）。 */
export interface KeyLike {
  key: string;
  code?: string;
  ctrlKey: boolean;
  metaKey: boolean;
  shiftKey: boolean;
  altKey: boolean;
}

/** 按键事件是否命中某个快捷键。Cmd 当 Ctrl；shift/alt 必须完全相等；键名按字符或物理键位任一匹配。 */
export function matchShortcut(e: KeyLike, shortcut: string): boolean {
  const parsed = parseShortcut(shortcut);
  if (parsed.ctrl !== (e.ctrlKey || e.metaKey)) return false;
  if (parsed.shift !== e.shiftKey) return false;
  if (parsed.alt !== e.altKey) return false;
  if (e.key.toLowerCase() === parsed.key) return true;
  return e.code !== undefined && e.code.toLowerCase() === parsed.key;
}

function shortcutList(shortcut: string | string[] | undefined): string[] {
  if (shortcut === undefined) return [];
  return Array.isArray(shortcut) ? shortcut : [shortcut];
}

/** 这次按键对应哪条命令；runnable = 这条命令当下能执行。没有命令认这个键 = null。 */
export function findCommandForKey(
  commands: CommandDef[],
  e: KeyLike,
): { command: CommandDef; runnable: boolean } | null {
  for (const command of commands) {
    if (command.hidden === true) continue;
    if (shortcutList(command.shortcut).some((s) => matchShortcut(e, s))) {
      // 不可用时仍返回它，让调用方吞掉按键，不漏给浏览器
      return { command, runnable: command.enabled !== false };
    }
  }
  return null;
}

/** 快捷键键名的显示文字（已是小写）。特殊键走表，其它单字母大写，其余原样。 */
const KEY_LABELS = new Map<string, string>([
  ["delete", "Delete"],
  ["backspace", "Backspace"],
  ["enter", "Enter"],
  ["escape", "Esc"],
  ["arrowleft", "←"],
  ["arrowright", "→"],
  ["arrowup", "↑"],
  ["arrowdown", "↓"],
  ["quote", "'"],
  ["semicolon", ";"],
  ["backslash", "\\"],
  ["space", "Space"],
  [" ", "Space"],
]);

function keyLabel(key: string): string {
  if (/^[a-z]$/.test(key)) return key.toUpperCase();
  return KEY_LABELS.get(key) ?? key;
}

/** 菜单上显示的快捷键文字（多个快捷键只显示第一个）；没有 = ""。 */
export function formatShortcut(shortcut: string | string[] | undefined): string {
  const first = shortcutList(shortcut)[0];
  if (first === undefined) return "";
  const parsed = parseShortcut(first);
  const parts: string[] = [];
  if (parsed.ctrl) parts.push("Ctrl");
  if (parsed.shift) parts.push("Shift");
  if (parsed.alt) parts.push("Alt");
  parts.push(keyLabel(parsed.key));
  return parts.join("+");
}
