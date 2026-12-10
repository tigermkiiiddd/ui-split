import type { EditorLayer } from "../../../image/layerDoc";
import { fmt } from "../../../i18n/format";
import { useMessages } from "../../../i18n/useMessages";
import { CommandButton } from "../shell/CommandButton";
import type { CommandDef } from "../shell/contract";

/**
 * 图层面板顶部一行：选中层的不透明度（滑条 + 数值）+ 锁定开关（PS 同款）。
 * 不透明度是直接编辑（连续输入），回调给容器；锁定是命令 layer.lock 的另一个入口，勾选态取自命令。
 * 没有选中层时整行禁用。
 */
export function LayerOpacityBar({
  layer,
  lockCommand,
  onOpacity,
}: {
  layer: EditorLayer | undefined;
  lockCommand: CommandDef;
  onOpacity: (id: string, v: number) => void;
}) {
  const m = useMessages();
  const pct = layer ? Math.round(layer.opacity * 100) : 100;
  return (
    <div className="le-lp-top">
      <span className="le-label">{m.layerEditorPanels.layerOpacityBar.opacity}</span>
      <input
        type="range"
        min={0}
        max={100}
        step={1}
        value={pct}
        disabled={!layer}
        onChange={(e) => layer && onOpacity(layer.id, Number(e.target.value) / 100)}
      />
      <input
        type="number"
        className="le-num le-lp-pct"
        min={0}
        max={100}
        value={pct}
        disabled={!layer}
        onChange={(e) => layer && onOpacity(layer.id, clampPct(e.target.value) / 100)}
      />
      <span className="le-pct">%</span>
      <CommandButton command={lockCommand} className="le-lp-lock" label="🔒" title={fmt(m.layerEditorPanels.layerOpacityBar.lockTip, { title: lockCommand.title, hint: lockCommand.hint ?? "" })} />
    </div>
  );
}

function clampPct(raw: string): number {
  const n = Number(raw);
  if (!Number.isFinite(n)) return 100;
  return Math.min(100, Math.max(0, Math.round(n)));
}
