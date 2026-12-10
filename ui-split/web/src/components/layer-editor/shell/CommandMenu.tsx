import { useEffect, useLayoutEffect, useMemo, useRef, useState } from "react";
import type { CommandDef } from "./contract";
import { CommandRow } from "./CommandRow";
import { clampToViewport, visibleMenuItems, type CommandMenuItem } from "./commandMenuModel";

/**
 * 通用弹出菜单（右键菜单）：给一组命令和屏幕坐标，画在那里。
 * 不认识任何具体命令——显隐、置灰、勾选全取自命令本身；点外面 / Esc / 点项后关闭。
 */
export function CommandMenu({
  items,
  x,
  y,
  onClose,
}: {
  items: readonly CommandMenuItem[];
  /** 弹出点（视口坐标，通常是鼠标位置） */
  x: number;
  y: number;
  onClose: () => void;
}) {
  const entries = useMemo(() => visibleMenuItems(items), [items]);
  const ref = useRef<HTMLDivElement>(null);
  const [pos, setPos] = useState({ x, y });

  // 量到真实尺寸后在绘制前收回视口，避免先闪在越界位置
  useLayoutEffect(() => {
    const el = ref.current;
    if (!el) return;
    const rect = el.getBoundingClientRect();
    setPos(
      clampToViewport({ x, y }, { w: rect.width, h: rect.height }, { w: window.innerWidth, h: window.innerHeight })
    );
  }, [x, y, entries.length]);

  // 点到菜单外收起；Esc 收起并吞键（不让它落到编辑器的关闭级联上）
  useEffect(() => {
    const onPointerDown = (e: PointerEvent) => {
      const el = ref.current;
      if (el && e.target instanceof Node && el.contains(e.target)) return;
      onClose();
    };
    const onKeyDown = (e: KeyboardEvent) => {
      if (e.key !== "Escape") return;
      e.preventDefault();
      e.stopPropagation();
      onClose();
    };
    window.addEventListener("pointerdown", onPointerDown, true);
    window.addEventListener("keydown", onKeyDown, true);
    return () => {
      window.removeEventListener("pointerdown", onPointerDown, true);
      window.removeEventListener("keydown", onKeyDown, true);
    };
  }, [onClose]);

  // 不可用的命令什么也不做、菜单不收起；可用的先收起再执行
  const runCommand = (command: CommandDef) => {
    if (command.enabled === false) return;
    onClose();
    command.run();
  };

  return (
    <div
      ref={ref}
      className="le-menu-pop le-cmd-menu"
      role="menu"
      style={{ left: pos.x, top: pos.y }}
      onContextMenu={(e) => e.preventDefault()}
    >
      {entries.map((item, i) =>
        item === "separator" ? (
          <div key={`sep-${i}`} className="le-menu-sep" role="separator" />
        ) : (
          <CommandRow key={item.id} command={item} onRun={runCommand} />
        )
      )}
    </div>
  );
}
