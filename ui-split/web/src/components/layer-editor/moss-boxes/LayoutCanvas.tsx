import { useCallback, useEffect, useRef, useState } from "react";
import {
  boxKind, boxSummary, clampMoveRect, clampRect, fitTextPx, resizeRect, snapRect, NORM_BASE,
  type LayoutDoc, type LayoutItem, type LayoutRect, type ResizeDir, type SnapGuide,
} from "../../../image/mossJson";
import { useMessages } from "../../../i18n/useMessages";
import { fmt } from "../../../i18n/format";

/**
 * 版面画布：框上直接编辑（canvas-ui.md 口径）。
 * 拖框体移动（自动吸附边/中线，按住 Alt 关闭）/ 拖八向手柄缩放 / 点选 / Alt+点击穿到下一层 / Del 删除 /
 * 方向键微调（Shift 十倍）/ 双击空白在该处加一块 / **双击框在框里直接写字**（字块=逐字文字，物/人块=外观描述）。
 * 框上只放「类型编号 + 备注（没备注取外观开头）」和字块的逐字文字，完整外观留在面板——提示词是给模型读的，铺在框上看不清。
 * 选中框与手柄画在独立的顶层，不抬高框本身：选中满版格后仍能点到压在上面的小框。
 * 拖拽与框内编辑走本地 live 态，松手/失焦一次写回（高频落库会被防抖与回源对账搅乱）。
 */

interface LiveBox {
  index: number;
  rect: LayoutRect;
  guides: SnapGuide[];
}

interface DragState {
  index: number;
  dir: ResizeDir | null; // null=移动
  startPointer: { x: number; y: number };
  startRect: LayoutRect;
  scale: number;
}

/** 吸附距离（屏幕 px，按画布缩放换算成画布坐标）。 */
const SNAP_SCREEN_PX = 6;
const HANDLES: ResizeDir[] = ["nw", "n", "ne", "e", "se", "s", "sw", "w"];

export function LayoutCanvas({
  doc, frameStyle, selected, onSelect, onAddAt, onChange, onDelete, onPatchItem, onEditEnd,
}: {
  doc: LayoutDoc;
  /** 媒体框尺寸（世界 px）：框先定形，画布填在框里。 */
  frameStyle: { width: number; height: number };
  selected: number;
  onSelect: (index: number) => void;
  /** 双击空白处加块（坐标由实现换算传回；不关心坐标的调用方传无参回调）。 */
  onAddAt?: (rect?: LayoutRect) => void;
  /** source：drag = 一次拖动/缩放手势松开时的一次性提交；nudge = 方向键微调（连续按可合并）。 */
  onChange: (items: LayoutItem[], source: "drag" | "nudge") => void;
  onDelete: (index: number) => void;
  /** 框内逐键文字（失焦/Esc 时 onEditEnd 收口成一条撤销）。 */
  onPatchItem: (index: number, patch: Partial<Omit<LayoutItem, "id">>) => void;
  onEditEnd: () => void;
}) {
  const m = useMessages();
  const lc = m.editors.jsonNode.canvas;
  const chips = m.editors.jsonNode.kindChip;
  const w = Number(doc.width) || NORM_BASE;
  const h = Number(doc.height) || NORM_BASE;
  const items = doc.items;
  const containerRef = useRef<HTMLDivElement>(null);
  const dragRef = useRef<DragState | null>(null);
  const [live, setLiveState] = useState<LiveBox | null>(null);
  // live 态同时存 ref：松手时要读最新值并落库，不能在 setState 更新函数里做副作用（可能在渲染期执行）
  const liveRef = useRef<LiveBox | null>(null);
  const setLive = useCallback((v: LiveBox | null) => {
    liveRef.current = v;
    setLiveState(v);
  }, []);
  // 框内编辑：双击框 → textarea 盖在框上直接写
  const [editing, setEditing] = useState<{ index: number; field: "text" | "caption" } | null>(null);
  const editRef = useRef<HTMLTextAreaElement>(null);

  useEffect(() => {
    const onUp = () => {
      const d = dragRef.current;
      const cur = liveRef.current;
      dragRef.current = null;
      setLive(null);
      if (cur && d) {
        onChange(items.map((it, i) => (i === cur.index ? { ...it, rect: cur.rect } : it)), "drag");
      }
    };
    const onMove = (e: PointerEvent) => {
      const d = dragRef.current;
      if (!d) return;
      const dx = (e.clientX - d.startPointer.x) / d.scale;
      const dy = (e.clientY - d.startPointer.y) / d.scale;
      const raw: LayoutRect = d.dir === null
        ? { x: d.startRect.x + dx, y: d.startRect.y + dy, w: d.startRect.w, h: d.startRect.h }
        : resizeRect(d.startRect, d.dir, dx, dy);
      const others = items.filter((_, i) => i !== d.index).map((it) => it.rect);
      const snapped = e.altKey
        ? { rect: raw, guides: [] }
        : snapRect(raw, d.dir, others, w, h, SNAP_SCREEN_PX / d.scale);
      const clamped = (d.dir === null ? clampMoveRect(snapped.rect, w, h) : clampRect(snapped.rect, w, h)) ?? snapped.rect;
      setLive({ index: d.index, rect: clamped, guides: snapped.guides });
    };
    window.addEventListener("pointermove", onMove);
    window.addEventListener("pointerup", onUp);
    return () => {
      window.removeEventListener("pointermove", onMove);
      window.removeEventListener("pointerup", onUp);
    };
  }, [items, onChange, w, h, setLive]);

  /** 指针下压着的一摞框（上层在前）。 */
  const stackAt = (e: React.PointerEvent) => {
    const rect = containerRef.current?.getBoundingClientRect();
    if (!rect || !(w > 0) || !(h > 0)) return [];
    const x = ((e.clientX - rect.left) / rect.width) * w;
    const y = ((e.clientY - rect.top) / rect.height) * h;
    const hits: number[] = [];
    items.forEach((it, i) => {
      const r = it.rect;
      if (x >= r.x && x <= r.x + r.w && y >= r.y && y <= r.y + r.h) hits.unshift(i);
    });
    return hits;
  };

  const startDrag = (e: React.PointerEvent, index: number, dir: ResizeDir | null) => {
    if (e.button !== 0 || editing) return;
    e.preventDefault();
    e.stopPropagation();
    // Alt+点击：在被压住的一摞里往下穿一层
    let target = index;
    if (e.altKey && dir === null) {
      const hits = stackAt(e);
      if (hits.length > 0) target = hits[(hits.indexOf(selected) + 1) % hits.length];
    }
    onSelect(target);
    containerRef.current?.focus();
    const rect = containerRef.current?.getBoundingClientRect();
    const scale = rect && w > 0 ? rect.width / w : 1;
    dragRef.current = {
      index: target,
      dir,
      startPointer: { x: e.clientX, y: e.clientY },
      startRect: { ...items[target].rect },
      scale,
    };
  };

  // 双击空白：在该处开一块（宽高取画布的 1/3 × 1/6，居中于点击点）
  const onDblClick = (e: React.MouseEvent) => {
    if (!onAddAt) return;
    const rect = containerRef.current?.getBoundingClientRect();
    if (!rect || !(w > 0) || !(h > 0)) { onAddAt(); return; }
    const cx = ((e.clientX - rect.left) / rect.width) * w;
    const cy = ((e.clientY - rect.top) / rect.height) * h;
    onAddAt(clampRect({ x: cx - w / 6, y: cy - h / 12, w: w / 3, h: h / 6 }, w, h) ?? undefined);
  };

  const onKeyDown = (e: React.KeyboardEvent) => {
    if (editing) return;
    if (selected < 0 || selected >= items.length) return;
    const step = e.shiftKey ? 10 : 1;
    if (e.key === "Delete" || e.key === "Backspace") {
      e.preventDefault();
      e.stopPropagation(); // 不让画布全局键盘把选中节点删了
      onDelete(selected);
      return;
    }
    const moves: Record<string, [number, number]> = {
      ArrowLeft: [-step, 0], ArrowRight: [step, 0], ArrowUp: [0, -step], ArrowDown: [0, step],
    };
    const mv = moves[e.key];
    if (!mv) return;
    const r = items[selected].rect;
    e.preventDefault();
    e.stopPropagation();
    const next = clampMoveRect({ x: r.x + mv[0], y: r.y + mv[1], w: r.w, h: r.h }, w, h);
    if (!next) return;
    onChange(items.map((it, i) => (i === selected ? { ...it, rect: next } : it)), "nudge");
  };

  // 双击框：字块编辑逐字文字，物/人块编辑外观描述——框上直接写（canvas-ui「框上直接写内容」）
  const startBoxEdit = (e: React.MouseEvent, index: number) => {
    e.stopPropagation();
    onSelect(index);
    setEditing({ index, field: items[index].label === "text" ? "text" : "caption" });
  };

  const pct = (v: number, total: number) => `${(v / total) * 100}%`;
  const rectStyle = (r: LayoutRect) => ({
    left: pct(r.x, w), top: pct(r.y, h), width: pct(r.w, w), height: pct(r.h, h),
  });
  const viewScale = frameStyle.height / (h || 1);
  const selRect: LayoutRect | null = selected >= 0 && selected < items.length
    ? (live?.index === selected ? live.rect : items[selected].rect)
    : null;

  return (
    <div
      ref={containerRef}
      className={"json-canvas" + (selected >= 0 ? " has-selection" : "")}
      style={frameStyle}
      tabIndex={0}
      onKeyDown={onKeyDown}
      onPointerDown={(e) => { if (e.button !== 0) return; onSelect(-1); setEditing(null); }}
      onDoubleClick={onDblClick}
      title={fmt(lc.title, { w, h })}
    >
      {items.length === 0 && <span className="json-canvas-hint muted">{lc.empty}</span>}
      {items.map((it, i) => {
        const r = live?.index === i ? live.rect : it.rect;
        const kind = boxKind(it);
        const isBg = r.x <= 0 && r.y <= 0 && r.x + r.w >= w && r.y + r.h >= h;
        const editingThis = editing?.index === i;
        const vertical = kind === "text" && !!it.bubble && doc.vertical !== false;
        const summary = kind === "text" ? "" : boxSummary(it);
        const badge = it.id || String(i + 1);
        return (
          <div
            key={it.id || i}
            className={`json-box is-${kind}` + (isBg ? " is-bg" : "") + (selected === i ? " is-selected" : "") + (editingThis ? " is-editing" : "")}
            style={rectStyle(r)}
            title={`${it.id ? `[${it.id}] ` : ""}${fmt(lc.boxTitle, { no: i + 1, label: it.label, caption: it.caption })}${it.text ? fmt(lc.textLine, { text: it.text }) : ""}\n${lc.boxDoubleClick}`}
            onPointerDown={(e) => startDrag(e, i, null)}
            onDoubleClick={(e) => startBoxEdit(e, i)}
          >
            <span className="json-node-box-no">{chips[kind]} {badge}</span>
            {editingThis ? (
              <textarea
                ref={editRef}
                className="json-box-edit"
                autoFocus
                value={(editing.field === "text" ? it.text : it.caption) ?? ""}
                placeholder={editing.field === "text" ? lc.textPlaceholder : lc.captionPlaceholder}
                onPointerDown={(e) => e.stopPropagation()}
                onDoubleClick={(e) => e.stopPropagation()}
                onChange={(e) => onPatchItem(i, editing.field === "text" ? { text: e.target.value } : { caption: e.target.value })}
                onBlur={() => { setEditing(null); onEditEnd(); }}
                onKeyDown={(e) => {
                  if (e.key === "Escape") { e.preventDefault(); e.stopPropagation(); setEditing(null); onEditEnd(); }
                  e.stopPropagation();
                }}
              />
            ) : (
              <>
                {/* 预览字号：块上显式 size（数字 px）优先，缺省按框铺满；两者都是预览概念，不进提示词 */}
                {kind === "text" && it.text ? (
                  <span
                    className={"json-node-box-text" + (vertical ? " is-vertical" : "")}
                    style={{ fontSize: (it.size ?? fitTextPx(it.text, r.w, r.h, vertical)) * viewScale }}
                  >
                    {it.text}
                  </span>
                ) : null}
                {summary ? <span className="json-box-summary">{summary}</span> : null}
              </>
            )}
          </div>
        );
      })}
      {/* 选中层：框线与手柄独立于框的层叠，不挡住压在上面的其它框 */}
      {selRect && !editing && (
        <div className="json-sel" style={rectStyle(selRect)}>
          {HANDLES.map((dir) => (
            <span key={dir} className={`json-handle h-${dir}`} onPointerDown={(e) => startDrag(e, selected, dir)} />
          ))}
          {live && <span className="json-sel-size">{Math.round(selRect.w)}×{Math.round(selRect.h)}</span>}
        </div>
      )}
      {live?.guides.map((g, i) => (
        <span
          key={i}
          className={"json-guide" + (g.x !== undefined ? " is-v" : " is-h")}
          style={g.x !== undefined ? { left: pct(g.x, w) } : { top: pct(g.y ?? 0, h) }}
        />
      ))}
    </div>
  );
}
