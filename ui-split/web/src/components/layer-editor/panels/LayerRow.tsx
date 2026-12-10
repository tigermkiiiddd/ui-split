import { useEffect, useRef } from "react";
import { maskApplies, type EditorLayer } from "../../../image/layerDoc";
import { fmt } from "../../../i18n/format";
import { useMessages } from "../../../i18n/useMessages";
import { LayerThumb, MaskThumb } from "./LayerThumbs";
import { EyeToggle } from "./EyeToggle";

/**
 * 图层面板的一行（纯展示 + 意图回调，不碰文档）：
 *   眼睛列 | 位图缩略图 [蒙版缩略图] | 名称（单行省略） | 右端小标记
 * 行内操作按钮只有蒙版缩略图角上的启停小开关（高频切换，用户 2026-11-11 要求一点即切）；
 * 其余操作在底部图标条、右键菜单和属性面板里，都是命令的入口。
 * 点行选中、眼睛的点击与拖扫、按住拖动排序，都由列表级手势（useLayerListGestures）按
 * data-layer-id / data-role 认出目标统一处理，这里只负责把这些标记画出来。
 */
export function LayerRow({
  layer,
  selected,
  buffer,
  maskBuffer,
  maskEditing,
  loadError,
  pixelVersion,
  dragging,
  renaming,
  onPickBitmap,
  onPickMask,
  onToggleMask,
  onStartRename,
  onCommitRename,
  onCancelRename,
}: {
  layer: EditorLayer;
  selected: boolean;
  buffer: HTMLCanvasElement | undefined;
  maskBuffer: HTMLCanvasElement | undefined;
  maskEditing: boolean;
  /** 该层载入失败原因（有值就把名称标成危险色） */
  loadError: string | undefined;
  pixelVersion: number;
  /** 正被拖动排序（整行半透明） */
  dragging: boolean;
  /** 名称处于行内改名态 */
  renaming: boolean;
  /** 点位图缩略图：选中并退出蒙版编辑 */
  onPickBitmap: () => void;
  /** 点蒙版缩略图：选中并进入蒙版编辑 */
  onPickMask: () => void;
  /** 蒙版缩略图角上的小开关 / Shift+点蒙版缩略图：停用 / 启用蒙版 */
  onToggleMask: () => void;
  onStartRename: () => void;
  onCommitRename: (name: string) => void;
  onCancelRename: () => void;
}) {
  const m = useMessages();
  const lp = m.layerEditorPanels.layerRow;
  const isCurve = (layer.kind ?? "pixel") === "curve";
  /** 蒙版挂着但开关关了：缩略图上打叉（PS 同款） */
  const maskOff = layer.hasMask === true && !maskApplies(layer);
  const cls = [
    "le-lp-row",
    selected && "on",
    !layer.visible && "hidden",
    dragging && "dragging",
    layer.locked && "locked",
  ]
    .filter(Boolean)
    .join(" ");
  return (
    <div className={cls} data-layer-id={layer.id}>
      {/* 眼睛的点击与拖扫由列表手势处理（按下即切换，PS 同款），不挂 onClick */}
      <EyeToggle visible={layer.visible} title={layer.visible ? lp.hideLayer : lp.showLayer} />
      <div className="le-lp-thumbs">
        {isCurve ? (
          <div className="le-thumb le-thumb-curve" title={lp.curveThumb}>
            ƒ
          </div>
        ) : (
          <>
            <div
              className={`le-thumb-slot${!maskEditing && selected ? " on" : ""}`}
              data-role="thumb-bitmap"
              title={maskEditing && selected ? lp.backToBitmap : lp.layerBitmap}
              onClick={onPickBitmap}
            >
              <LayerThumb buffer={buffer} pixelVersion={pixelVersion} alt={layer.name} />
              {/* 图层种类角标（PS 智能对象同款：缩略图右下角）；不接鼠标，点它等于点缩略图 */}
              {layer.kind === "smart" && (
                <span className="le-thumb-badge smart" title={lp.smartBadge}>
                  ✦
                </span>
              )}
              {layer.kind === "text" && (
                <span className="le-thumb-badge text" title={lp.textBadge}>
                  T
                </span>
              )}
            </div>
            {layer.hasMask && (
              <div
                className={`le-thumb-slot le-thumb-slot-mask${maskEditing ? " on" : ""}${maskOff ? " off" : ""}`}
                data-role="thumb-mask"
                title={
                  (maskOff ? lp.maskDisabled : maskEditing ? lp.maskEditing : lp.maskIdle) + "\n" + lp.shiftToggleHint
                }
                onClick={(e) => (e.shiftKey ? onToggleMask() : onPickMask())}
              >
                <MaskThumb maskBuffer={maskBuffer} pixelVersion={pixelVersion} />
                {/* 启停小开关：悬停缩略图时出现、停用时常显，一点即切（与 Shift+点、「图层蒙版 → 启用蒙版」同一个动作）。
                    列表手势认 data-role 让路，按它不选层、不起拖动排序。 */}
                <button
                  type="button"
                  className={`le-mask-switch${maskOff ? "" : " on"}`}
                  data-role="mask-toggle"
                  tabIndex={-1}
                  aria-pressed={!maskOff}
                  title={maskOff ? lp.enableMask : lp.disableMask}
                  onClick={(e) => {
                    e.stopPropagation();
                    onToggleMask();
                  }}
                />
              </div>
            )}
          </>
        )}
      </div>
      {renaming ? (
        <RenameInput initial={layer.name} onCommit={onCommitRename} onCancel={onCancelRename} />
      ) : (
        <span
          className={`le-lp-name${loadError ? " bad" : ""}`}
          data-role="name"
          title={loadError ? fmt(lp.loadFailed, { reason: loadError }) : fmt(lp.renameHint, { name: layer.name })}
          onDoubleClick={onStartRename}
        >
          {layer.name}
        </span>
      )}
      <span className="le-lp-marks">
        {layer.locked && (
          <span className="le-lp-mark" title={lp.locked}>
            🔒
          </span>
        )}
      </span>
    </div>
  );
}

/**
 * 行内改名输入框：Enter 或失焦提交，Esc 取消。
 * done 标记保证「Esc 取消后随之而来的失焦」不会把刚取消的内容又提交一遍。
 */
function RenameInput({
  initial,
  onCommit,
  onCancel,
}: {
  initial: string;
  onCommit: (name: string) => void;
  onCancel: () => void;
}) {
  const m = useMessages();
  const ref = useRef<HTMLInputElement>(null);
  const done = useRef(false);
  useEffect(() => {
    ref.current?.focus();
    ref.current?.select();
  }, []);
  const commit = () => {
    if (done.current) return;
    done.current = true;
    onCommit(ref.current?.value ?? initial);
  };
  const cancel = () => {
    if (done.current) return;
    done.current = true;
    onCancel();
  };
  return (
    <input
      ref={ref}
      className="le-lp-rename"
      defaultValue={initial}
      title={m.layerEditorPanels.layerRow.renameTip}
      onKeyDown={(e) => {
        if (e.key === "Enter") {
          e.preventDefault();
          commit();
        } else if (e.key === "Escape") {
          e.preventDefault();
          cancel();
        }
      }}
      onBlur={commit}
    />
  );
}
