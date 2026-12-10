import { useCallback, useEffect, useRef, useState } from "react";
import { LAYER_EDITOR } from "../../../config/settings";
import { toggleMaskEnabled, type LayerDoc } from "../../../image/layerDoc";
import { CommandButton } from "../shell/CommandButton";
import { CommandMenu } from "../shell/CommandMenu";
import type { CommandMenuItem } from "../shell/commandMenuModel";
import { requireCommand } from "../shell/commands";
import type { CommandDef } from "../shell/contract";
import { fmt } from "../../../i18n/format";
import { useMessages } from "../../../i18n/useMessages";
import { LayerOpacityBar } from "./LayerOpacityBar";
import { LayerRow } from "./LayerRow";
import { PendingCandidatesGroup } from "./pending/PendingCandidatesGroup";
import type { PendingCandidate } from "./pending/pendingCandidates";
import { targetIndexOfSlot, type DocEdit } from "./layerListModel";
import { useLayerListGestures } from "./useLayerListGestures";

/** 底部图标条：自左至右的六个命令入口（图标当按钮文字，悬停提示取命令标题 + 说明）。 */
const STRIP: { id: string; icon: string }[] = [
  { id: "layer.newBlank", icon: "＋" },
  { id: "layer.newCurve", icon: "ƒ" },
  { id: "layer.mask.add", icon: "◐" },
  { id: "layer.mergeDown", icon: "⤓" },
  { id: "layer.duplicate", icon: "⧉" },
  { id: "layer.delete", icon: "🗑" },
];

/** 右键菜单的命令清单（按分组）；隐藏的命令由 CommandMenu 自己滤掉，不可用的置灰。 */
const CONTEXT_MENU: (string | "separator")[] = [
  "layer.duplicate",
  "layer.delete",
  "layer.mergeDown",
  "separator",
  "layer.moveUp",
  "layer.moveDown",
  "separator",
  "layer.visible",
  "layer.lock",
  "separator",
  "layer.mask.add",
  "layer.mask.edit",
  "layer.mask.enabled",
  "layer.mask.remove",
  "separator",
  "layer.editCurve",
  "layer.rasterize",
  "file.exportSmart",
  "separator",
  "ai.removeSplit",
  "ai.inpaint",
];

export interface LayersPanelProps {
  doc: LayerDoc;
  buffers: ReadonlyMap<string, HTMLCanvasElement>;
  /** 图层蒙版缓冲（layerId → canvas） */
  masks: ReadonlyMap<string, HTMLCanvasElement>;
  /** 正在编辑蒙版的层 id；null = 正常编辑位图 */
  maskEditId: string | null;
  /** 载入失败原因（层 id → 可读文案） */
  loadErrors: ReadonlyMap<string, string>;
  /** 缓冲原地修改，靠它触发缩略图重画 */
  pixelVersion: number;
  /** 外壳递来的合并命令表：底部图标条、锁定开关、右键菜单都是这些命令的入口 */
  commands: CommandDef[];
  onRetryLoad: () => void;
  /** 选层不进撤销栈（它是工作状态不是编辑） */
  onSelect: (id: string) => void;
  onRename: (id: string, name: string) => void;
  onOpacity: (id: string, v: number) => void;
  /** 进入/退出某层的蒙版编辑态（点缩略图的直接操作；null = 退出） */
  onSetMaskEdit: (id: string | null) => void;
  /** 眼睛拖扫、拖动排序、独显对文档的写入口 */
  docEdit: DocEdit;
  /** 面板里有手势进行中 / 右键菜单开着：容器据此让编辑器快捷键让路（Esc 不能顺手关掉整个编辑器） */
  onInteractionChange: (active: boolean) => void;
  /** 拆 UI 待审候选（只读，与正式图层隔开成一组）；缺省 = 没有待审组 */
  pendingCandidates?: PendingCandidate[];
  showPending?: boolean;
  onTogglePending?: () => void;
  /** 待审审批（采用 / 驳回）；缺省 = 只读 */
  onReviewPending?: (action: "approve" | "reject", c: PendingCandidate) => Promise<void>;
}

/**
 * 「图层」面板（PS 风格）：顶部不透明度 + 锁定，中间图层列表（栈顶在上），底部命令图标条。
 * 数据与动作全由容器注入；行内不放操作按钮，操作都走命令（底部条 / 右键菜单 / 属性面板）。
 */
export function LayersPanel({
  doc,
  buffers,
  masks,
  maskEditId,
  loadErrors,
  pixelVersion,
  commands,
  onRetryLoad,
  onSelect,
  onRename,
  onOpacity,
  onSetMaskEdit,
  docEdit,
  onInteractionChange,
  pendingCandidates = [],
  showPending = true,
  onTogglePending,
  onReviewPending,
}: LayersPanelProps) {
  const m = useMessages();
  const rows = [...doc.layers].reverse();
  const selected = doc.layers.find((l) => l.id === doc.selectedId);
  const [renamingId, setRenamingId] = useState<string | null>(null);
  const [menu, setMenu] = useState<{ x: number; y: number } | null>(null);
  const closeMenu = useCallback(() => setMenu(null), []);

  const { listRef, dragView, onPointerDown } = useLayerListGestures({ doc, docEdit, onSelect, onInteractionChange });

  // 右键菜单开着期间同样要让编辑器快捷键让路；只在开/关变化时通知一次
  const menuOpen = menu !== null;
  const notifiedMenu = useRef(false);
  const latestNotify = useRef(onInteractionChange);
  latestNotify.current = onInteractionChange;
  useEffect(() => {
    if (notifiedMenu.current === menuOpen) return;
    notifiedMenu.current = menuOpen;
    latestNotify.current(menuOpen);
  }, [menuOpen]);
  useEffect(
    () => () => {
      if (notifiedMenu.current) latestNotify.current(false);
    },
    []
  );

  const commitRename = (id: string, name: string) => {
    setRenamingId(null);
    const next = name.trim();
    if (next !== "") onRename(id, next);
  };

  const menuItems: CommandMenuItem[] = CONTEXT_MENU.map((x) => (x === "separator" ? x : requireCommand(commands, x)));

  // 插入线：被拖层落在它自己上下沿时等于没动，不画（和 PS 一样，松手也不产生撤销）
  const insertSlot = (() => {
    if (!dragView || dragView.slot === null) return null;
    const from = doc.layers.findIndex((l) => l.id === dragView.id);
    if (from < 0) return null;
    return targetIndexOfSlot(dragView.slot, doc.layers.length, from) === from ? null : dragView.slot;
  })();

  return (
    <div className="le-lp">
      <LayerOpacityBar layer={selected} lockCommand={requireCommand(commands, "layer.lock")} onOpacity={onOpacity} />

      {loadErrors.size > 0 && (
        <div className="le-load-error">
          <span title={Array.from(loadErrors.values()).join("\n")}>
            {fmt(m.layerEditorPanels.layersPanel.loadErrors, { count: loadErrors.size, first: [...loadErrors.values()][0] ?? "" })}
          </span>
          <button type="button" onClick={onRetryLoad}>
            {m.layerEditorPanels.layersPanel.retry}
          </button>
        </div>
      )}

      <div
        ref={listRef}
        className="le-lp-list"
        onPointerDown={onPointerDown}
        onContextMenu={(e) => {
          e.preventDefault();
          const id = (e.target as HTMLElement).closest<HTMLElement>("[data-layer-id]")?.dataset.layerId;
          if (!id) return;
          // 先选中再弹菜单：菜单里的命令都作用于选中层
          onSelect(id);
          setMenu({ x: e.clientX, y: e.clientY });
        }}
      >
        {rows.length === 0 && (
          <div className="le-empty">{m.layerEditorPanels.layersPanel.empty}</div>
        )}
        {rows.map((layer) => (
          <LayerRow
            key={layer.id}
            layer={layer}
            selected={layer.id === doc.selectedId}
            buffer={buffers.get(layer.id)}
            maskBuffer={layer.hasMask ? masks.get(layer.id) : undefined}
            maskEditing={maskEditId === layer.id}
            loadError={loadErrors.get(layer.id)}
            pixelVersion={pixelVersion}
            dragging={dragView?.id === layer.id}
            renaming={renamingId === layer.id}
            onPickBitmap={() => {
              onSelect(layer.id);
              onSetMaskEdit(null);
            }}
            onPickMask={() => onSetMaskEdit(layer.id)}
            onToggleMask={() => docEdit.view((d) => toggleMaskEnabled(d, layer.id))}
            onStartRename={() => setRenamingId(layer.id)}
            onCommitRename={(name) => commitRename(layer.id, name)}
            onCancelRename={() => setRenamingId(null)}
          />
        ))}
        {insertSlot !== null && <div className="le-lp-insert" style={{ top: insertSlot * LAYER_EDITOR.layerRowHeightPx }} />}
      </div>

      {onTogglePending && (
        <PendingCandidatesGroup candidates={pendingCandidates} visible={showPending} onToggleVisible={onTogglePending} onReview={onReviewPending} />
      )}

      <div className="le-lp-strip">
        {STRIP.map(({ id, icon }) => {
          const command = requireCommand(commands, id);
          return (
            <CommandButton
              key={id}
              command={command}
              className="le-lp-strip-btn"
              label={icon}
              title={command.hint ? fmt(m.layerEditorPanels.layersPanel.commandTip, { title: command.title, hint: command.hint }) : command.title}
            />
          );
        })}
      </div>

      {menu && <CommandMenu items={menuItems} x={menu.x} y={menu.y} onClose={closeMenu} />}
    </div>
  );
}
