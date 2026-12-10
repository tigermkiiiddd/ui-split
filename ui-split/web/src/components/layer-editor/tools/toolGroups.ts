import { msg } from "../../../i18n/messages";
import type { EditorTool } from "../useEditorLoop";

/** 工具模式 id：就是画布工具 EditorTool（一个模式对应一种画布手势）。 */
export type ToolModeId = EditorTool;

export interface ToolMode {
  id: ToolModeId;
  /** 选项栏模式开关上的文字 */
  title: string;
  /** 单字符图标 */
  icon: string;
  /**
   * 切到这个模式的快捷键字母（大写，Photoshop 键位）；没有 = undefined。
   * 同一工具的几个模式可以共用一个字母（PS 口径）：按字母回到该工具上次用的模式，Shift+字母在共用它的模式间轮换。
   */
  key?: string;
}

export interface ToolGroup {
  id: string;
  /** 工具名 */
  title: string;
  /** 工具栏图标（该工具未记住模式时显示） */
  icon: string;
  /** 整个工具的组合键（写法同命令快捷键，如 "Ctrl+T"）：由对应命令触发，这里只用于悬停提示。 */
  chord?: string;
  modes: readonly ToolMode[];
}

/**
 * 拆层工作台工具集（3 组，工具栏自上而下的顺序，键位对齐 Photoshop）。
 *
 * 只保留覆盖「人工介入」的工具：框选区（bbox）→ AI 抠图/移除 → 调层级 → 导出。
 * 绘图类（画笔/铅笔/橡皮/取色/吸管/油漆桶/渐变/形状）与整层变换类（缩放/斜切）全部删除——
 * 它们属于绘图软件，不是拆层工作流的一部分。
 * 标题是 getter，取用时才按当前语言求值（模块加载时语言可能还未定）。
 */
export const TOOL_GROUPS: readonly ToolGroup[] = [
  {
    id: "move",
    get title() {
      return msg().layerEditor.tools.move;
    },
    icon: "✥",
    modes: [{ id: "move", get title() { return msg().layerEditor.tools.move; }, icon: "✥", key: "V" }],
  },
  {
    id: "marquee",
    get title() {
      return msg().layerEditor.tools.marquee;
    },
    icon: "⬚",
    modes: [
      { id: "select", get title() { return msg().layerEditor.tools.rectangle; }, icon: "⬚", key: "M" },
      { id: "ellipse", get title() { return msg().layerEditor.tools.ellipse; }, icon: "◯", key: "M" },
    ],
  },
  {
    id: "text",
    get title() {
      return msg().layerEditor.tools.text;
    },
    icon: "T",
    modes: [{ id: "text", get title() { return msg().layerEditor.tools.text; }, icon: "T", key: "T" }],
  },
];

/** 某个模式属于哪个工具；找不到 = undefined。 */
export function groupOfMode(mode: ToolModeId): ToolGroup | undefined {
  return TOOL_GROUPS.find((g) => g.modes.some((m) => m.id === mode));
}

/** 各工具上次用的模式：group id → mode id。 */
export type LastModes = Readonly<Record<string, ToolModeId>>;

/** 点工具栏上的某个工具时该切到哪个模式：上次在该工具下用过的模式；没用过 = 第一个模式。记的模式已不在该工具里 = 第一个模式。 */
export function modeForGroup(group: ToolGroup, last: LastModes): ToolModeId {
  const remembered = last[group.id];
  if (remembered !== undefined && group.modes.some((m) => m.id === remembered)) return remembered;
  return group.modes[0].id;
}

/** 切到某个模式后更新记忆（返回新对象；模式不属于任何工具 = 原样返回）。 */
export function rememberMode(last: LastModes, mode: ToolModeId): LastModes {
  const group = groupOfMode(mode);
  if (!group) return last;
  return { ...last, [group.id]: mode };
}

/**
 * 快捷键字母（不分大小写）→ 该切到的模式；没有工具认这个键 = undefined。Photoshop 口径：
 * - 当前模式不认这个键：切到认它的工具上次用的模式（那个模式不认这个键 / 没用过 = 认它的第一个模式）；
 * - 当前模式就认这个键：不带 cycle = 原地不动；cycle（Shift+字母）= 轮到下一个认它的模式，到头回第一个。
 */
export function modeForKey(
  key: string,
  ctx: { active: ToolModeId; last: LastModes; cycle: boolean }
): ToolModeId | undefined {
  const k = key.toUpperCase();
  for (const g of TOOL_GROUPS) {
    const hits = g.modes.filter((m) => m.key === k);
    if (hits.length === 0) continue;
    const at = hits.findIndex((m) => m.id === ctx.active);
    if (at >= 0) return ctx.cycle ? hits[(at + 1) % hits.length].id : ctx.active;
    const remembered = ctx.last[g.id];
    return hits.some((m) => m.id === remembered) ? remembered : hits[0].id;
  }
  return undefined;
}

/**
 * 工具栏按钮的悬停提示：只有一个模式的工具是一行「工具名（快捷键）」；
 * 多模式工具第一行是工具名（有整工具组合键时带上），之后每个模式一行「模式文字（快捷键）」，没有快捷键的不带括号。
 */
export function groupTooltip(group: ToolGroup): string {
  const label = (text: string, key?: string) => (key ? `${text}（${key}）` : text);
  if (group.modes.length === 1) return label(group.title, group.chord ?? group.modes[0].key);
  return [label(group.title, group.chord), ...group.modes.map((m) => label(m.title, m.key))].join("\n");
}
