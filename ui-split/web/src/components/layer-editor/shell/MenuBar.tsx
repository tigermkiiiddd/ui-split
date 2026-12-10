import { useEffect, useRef, useState, type ReactNode } from "react";
import type { CommandDef } from "./contract";
import type { MenuEntry, MenuModel } from "./commands";
import { CommandRow } from "./CommandRow";

/**
 * 顶部下拉菜单栏（文件 / 编辑 / 图像 …）。只负责画与交互，不排序、不过滤、不写任何具体命令：
 * 菜单树由 commands.ts 的 buildMenus 排好，这里照单渲染。
 *
 * 展开状态只存在本组件里（同一时刻至多一个顶层菜单、至多一个子菜单）；
 * 对外只通过 onOpenChange 通知「有没有菜单展开」，供调用方屏蔽编辑器快捷键。
 */

export interface MenuBarProps {
  menus: MenuModel[];
  /** 右端主操作区的内容（保存按钮等），由调用方给。 */
  right?: ReactNode;
  /** 中段（菜单与右端之间的空白）：只放状态条这类只读内容，超长在此截断，不挡菜单。 */
  center?: ReactNode;
  /** 有任一菜单展开/全部收起时通知（调用方据此在菜单展开期间屏蔽编辑器快捷键）。 */
  onOpenChange?: (open: boolean) => void;
}

export function MenuBar({ menus, right, center, onOpenChange }: MenuBarProps) {
  const [openId, setOpenId] = useState<string | null>(null);
  const [subOpen, setSubOpen] = useState<string | null>(null);
  const titlesRef = useRef<HTMLDivElement>(null);
  const isOpen = openId !== null;

  // 展开/收起的变化才通知一次；A 切到 B 时 isOpen 不变，不多发
  const notifiedRef = useRef(false);
  useEffect(() => {
    if (notifiedRef.current === isOpen) return;
    notifiedRef.current = isOpen;
    onOpenChange?.(isOpen);
  }, [isOpen, onOpenChange]);

  // 展开期间：窗口级捕获 pointerdown（点到菜单栏外收起）与 Escape（收起并吞键）
  useEffect(() => {
    if (!isOpen) return;
    const closeAll = () => {
      setOpenId(null);
      setSubOpen(null);
    };
    const onPointerDown = (e: PointerEvent) => {
      const bar = titlesRef.current;
      if (bar && e.target instanceof Node && bar.contains(e.target)) return;
      closeAll();
    };
    const onKeyDown = (e: KeyboardEvent) => {
      if (e.key !== "Escape") return;
      e.preventDefault();
      closeAll();
    };
    window.addEventListener("pointerdown", onPointerDown, true);
    window.addEventListener("keydown", onKeyDown, true);
    return () => {
      window.removeEventListener("pointerdown", onPointerDown, true);
      window.removeEventListener("keydown", onKeyDown, true);
    };
  }, [isOpen]);

  const closeAll = () => {
    setOpenId(null);
    setSubOpen(null);
  };

  // 先收起全部，再执行命令；不可用的命令什么也不做、菜单不收起
  const runCommand = (command: CommandDef) => {
    if (command.enabled === false) return;
    closeAll();
    command.run();
  };

  return (
    <div className="le-menu-bar" role="menubar">
      <div className="le-menu-titles" ref={titlesRef}>
        {menus.map((menu) => {
          const open = openId === menu.id;
          return (
            <div key={menu.id} className="le-menu" data-menu-id={menu.id}>
              <button
                type="button"
                className={open ? "le-menu-title open" : "le-menu-title"}
                aria-haspopup="menu"
                aria-expanded={open}
                onClick={() => {
                  setSubOpen(null);
                  setOpenId(open ? null : menu.id);
                }}
                onMouseEnter={() => {
                  if (openId !== null && openId !== menu.id) {
                    setSubOpen(null);
                    setOpenId(menu.id);
                  }
                }}
              >
                {menu.title}
              </button>
              {open && (
                <div className="le-menu-pop" role="menu">
                  <MenuEntries
                    entries={menu.entries}
                    subOpen={subOpen}
                    onSubOpen={setSubOpen}
                    onRun={runCommand}
                  />
                </div>
              )}
            </div>
          );
        })}
      </div>
      <div className="le-menu-center">{center}</div>
      <div className="le-head-right">{right}</div>
    </div>
  );
}

interface MenuEntriesProps {
  entries: MenuEntry[];
  /** 当前展开的子菜单标题（只在顶层弹层里有意义）。 */
  subOpen: string | null;
  onSubOpen: (title: string | null) => void;
  onRun: (command: CommandDef) => void;
  /** 是否为子弹层：子弹层里不再嵌套，也不因悬停改变子菜单状态。 */
  inSub?: boolean;
}

/** 弹层里的一组行：命令、分隔线、子菜单标题（展开时带出子弹层）。 */
function MenuEntries({ entries, subOpen, onSubOpen, onRun, inSub = false }: MenuEntriesProps) {
  return (
    <>
      {entries.map((entry, i) => {
        if (entry.kind === "separator") {
          return (
            <div
              key={`sep-${i}`}
              className="le-menu-sep"
              role="separator"
              onMouseEnter={inSub ? undefined : () => onSubOpen(null)}
            />
          );
        }
        if (entry.kind === "command") {
          return (
            <CommandRow
              key={entry.command.id}
              command={entry.command}
              onRun={onRun}
              onHover={inSub ? undefined : () => onSubOpen(null)}
            />
          );
        }
        // 子菜单：标题悬停或点击即展开
        const expanded = subOpen === entry.title;
        return (
          <div key={`sub-${entry.title}`} className="le-menu-sub">
            <button
              type="button"
              className="le-menu-item le-menu-sub-title"
              role="menuitem"
              aria-haspopup="menu"
              aria-expanded={expanded}
              onMouseEnter={() => onSubOpen(entry.title)}
              onClick={() => onSubOpen(entry.title)}
            >
              <span className="le-menu-check" />
              <span className="le-menu-label">{entry.title}</span>
              <span className="le-menu-arrow">▸</span>
            </button>
            {expanded && (
              <div className="le-menu-pop le-menu-subpop" role="menu">
                <MenuEntries entries={entry.entries} subOpen={null} onSubOpen={() => {}} onRun={onRun} inSub />
              </div>
            )}
          </div>
        );
      })}
    </>
  );
}
