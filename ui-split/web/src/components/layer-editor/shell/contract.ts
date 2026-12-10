import type { ReactNode } from "react";

/**
 * 图片编辑器「外壳 ↔ 插件」契约（docs/plans/2026-11-11-layer-editor-ps-redesign.md §6）。
 *
 * 三层：内核（文档/像素/选区/历史，无界面）→ 外壳（分区空架子，不含任何具体功能）→ 插件（一个能力一个目录）。
 * 插件是一个 hook：读内核与容器给的上下文，返回它向外壳**登记**的内容（PluginContribution）。
 * 外壳只认这里的类型，不认识任何具体插件；插件之间不互相 import。
 *
 * 登记内容是**每次渲染重算的普通数据**：`enabled` / `checked` / `hidden` 都是当下的布尔值，
 * `run` 是闭包了当前状态的函数——外壳拿到什么就画什么，不自己存一份状态。
 *
 * 本文件只放已有承载的扩展点（命令、面板）。工具 / 浮动条 / 画布叠加层 / 状态栏项
 * 在对应外壳分区落地时再加，不预先声明没人用的类型。
 */

/* ------------------------------------------------------------------ 命令 */

/** 顶栏下拉菜单的固定清单；显示顺序与标题单源在 shell/commands.ts 的 MENUS。 */
export type MenuId = "ai" | "edit" | "image" | "layer" | "select" | "view" | "window";

/** 命令在菜单里的位置。 */
export interface CommandMenuSlot {
  id: MenuId;
  /** 组号：同菜单内按组号升序排；相邻两组之间画一条分隔线。 */
  group: number;
  /** 组内顺序（升序）。 */
  order: number;
  /** 二级菜单标题：给出 = 这条命令收进该标题的子菜单里（同标题的命令归同一个子菜单）。 */
  submenu?: string;
}

/**
 * 命令：界面触发行为的**唯一**通道。菜单项、快捷键、右键菜单、浮动条按钮都只是它的入口，
 * 不各写一份逻辑、不各判一遍可用条件。
 */
export interface CommandDef {
  /** 全局唯一，形如 "edit.undo"；重复登记是装配错误（合并时抛出）。 */
  id: string;
  /** 菜单上的文字。 */
  title: string;
  /** 菜单位置；不给 = 不进菜单（只经快捷键或别的入口触发）。 */
  menu?: CommandMenuSlot;
  /**
   * 快捷键，写法见 shell/commands.ts 的 parseShortcut："Ctrl+Z"、"Ctrl+Shift+Z"、"Delete"、"\\"。
   * 多个 = 都能触发，菜单上显示第一个。
   */
  shortcut?: string | string[];
  /** 当下能否执行；缺省 true。不可用时菜单项置灰、快捷键不触发。 */
  enabled?: boolean;
  /** 勾选型命令（标尺、网格吸附…）的当前状态；给出 = 菜单项前显示勾选标记。 */
  checked?: boolean;
  /** 当下不该出现在菜单里（例如只属于逐帧素材的命令）；隐藏的命令快捷键也不触发。 */
  hidden?: boolean;
  /** 悬停提示（比 title 更长的说明）。 */
  hint?: string;
  /** 色块型命令（底色预设…）：菜单项文字前画一个这个颜色的小方块（CSS 颜色值）。 */
  swatch?: string;
  run: () => void;
}

/* ------------------------------------------------------------------ 面板 */

/**
 * 外壳在画面板时交给它的上下文：面板里的按钮都是命令的入口，要读的是**合并后的**完整命令表
 * （一个面板常要用别的插件登记的命令，插件之间又不互相 import，只能由外壳统一递）。
 */
export interface PanelContext {
  commands: CommandDef[];
}

/**
 * 面板：住在面板坞里的一块常驻内容。折叠、调宽、显隐由外壳统一提供，插件只交内容。
 */
export interface PanelDef {
  /** 全局唯一，形如 "layers"；也是折叠状态持久化的键。 */
  id: string;
  title: string;
  /** 在坞里自上而下的顺序（升序）。 */
  order: number;
  /** 占满坞里的剩余高度并自带滚动（图层列表、Agent 对话这类长内容）；多块同时展开时平分剩余高度。 */
  grow?: boolean;
  /**
   * 独占：登记了它，坞里就只显示它一块、占满整列、不带折叠标题（显隐由登记方自己的命令管）。
   * 给「用它时用不到别的面板」的内容（Agent 对话）；同时登记多块独占取排序最前的一块。
   */
  exclusive?: boolean;
  /** 首次出现时是否折叠；之后以用户上次的操作为准。 */
  defaultCollapsed?: boolean;
  render: (ctx: PanelContext) => ReactNode;
}

/* ------------------------------------------------------------------ 画布叠加层 */

/** 叠加层渲染拿到的坐标助手：文档像素（画布坐标系）→ 舞台屏幕像素。 */
export interface OverlayHelpers {
  toScreen: (x: number, y: number) => { x: number; y: number };
  /** 当前视图缩放（标签字号这类屏幕量不随缩放、框线粗细要除它时用）。 */
  zoom: number;
}

/**
 * 画布叠加层：跟随画布视口变换的 DOM 层（在画布内容之上、标尺之下），随缩放/平移移动。
 * 命中：容器本身 pointer-events:none，叠加层里的交互元素自己开 auto。
 * （2026-11-12 拆 UI 元素框落地时新增的扩展点；此前只有命令/面板。）
 */
export interface CanvasOverlayDef {
  /** 全局唯一，形如 "uiSplitBoxes"；重复登记是装配错误（合并时抛出）。 */
  id: string;
  render: (helpers: OverlayHelpers) => ReactNode;
}

/* ------------------------------------------------------------------ 插件 */

/** 一个插件向外壳登记的全部内容。 */
export interface PluginContribution {
  commands?: CommandDef[];
  panels?: PanelDef[];
  /** 画布叠加层。 */
  overlays?: CanvasOverlayDef[];
}
