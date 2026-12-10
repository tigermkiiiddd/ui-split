import { useEffect, useState, type ReactNode } from "react";
import type { EditorLayer, TextBox, TextFit, TextParams } from "../../../image/layerDoc";
import { fmt } from "../../../i18n/format";
import { useMessages } from "../../../i18n/useMessages";
import { TextEffectFields } from "../TextEffectFields";
import { CommandButton } from "../shell/CommandButton";
import { requireCommand } from "../shell/commands";
import type { CommandDef } from "../shell/contract";

const H_ALIGN_OPTIONS: readonly NonNullable<TextParams["hAlign"]>[] = ["left", "center", "right"];

const V_ALIGN_OPTIONS: readonly NonNullable<TextParams["vAlign"]>[] = ["top", "middle", "bottom"];

/** 文字层没有框记录时的缺省框（旧文档）：原点、按墨迹尺寸。 */
const DEFAULT_BOX: TextBox = { x: 0, y: 0, w: null, h: null };

/**
 * 「属性」面板：选中层的只读信息 + 按图层类型出现的操作/参数组。
 * 命令类操作全是对应命令的按钮入口；**文字组**是唯一的参数例外——文字位图只有后端一处渲染，
 * 这里的每个控件只改属性、触发后端重渲染（onPatch），本面板不画任何文字。
 */
export function PropertiesPanel(props: {
  layer: EditorLayer | undefined;
  commands: CommandDef[];
  /** 文字图层（H 包）：字体清单与改参入口；选中非文字层时不给。 */
  text?: {
    fonts: string[] | null;
    onPatch: (layerId: string, patch: Partial<TextParams>) => void;
  };
}) {
  const m = useMessages();
  const p = m.layerEditorPanels.propertiesPanel;
  const { layer, commands, text } = props;
  if (!layer) return <div className="le-pp-empty">{p.noLayer}</div>;
  const kind = layer.kind ?? "pixel";
  const button = (id: string, label: string, className = "le-pp-btn") => (
    <CommandButton command={requireCommand(commands, id)} className={className} label={label} />
  );
  const row = (label: string, title: string, children: ReactNode) => (
    <div className="le-pp-row" title={title}>
      <span className="le-label">{label}</span>
      {children}
    </div>
  );
  const text_ = layer.kind === "text" ? (layer.text ?? { content: "", fontSize: 48 }) : null;
  const box = text_?.box ?? DEFAULT_BOX;
  const patchText = (patch: Partial<TextParams>) => text?.onPatch(layer.id, patch);

  return (
    <div className="le-pp">
      <div className="le-pp-info">
        {fmt(p.position, { x: Math.round(layer.x), y: Math.round(layer.y), w: Math.round(layer.w), h: Math.round(layer.h) })}
        {layer.srcW > 0 ? fmt(p.pixelSize, { w: layer.srcW, h: layer.srcH }) : ""}
      </div>
      {row(
        p.flip,
        p.flipTip,
        <>
          {button("edit.flipH", p.flipHorizontal)}
          {button("edit.flipV", p.flipVertical)}
        </>
      )}
      {kind === "smart" &&
        row(
          p.smart,
          p.smartTip,
          <>
            {button("file.exportSmart", p.exportHd)}
            {button("layer.rasterize", p.rasterize)}
          </>
        )}
      {kind === "text" && text_ && text && (
        <>
          <div className="le-pp-text" style={{ display: "flex", flexDirection: "column", gap: 4 }}>
            <label className="le-pp-row" title={p.contentTip}>
              <span className="le-label">{p.content}</span>
              <textarea
                className="le-input"
                rows={2}
                value={text_.content}
                onChange={(e) => patchText({ content: e.target.value })}
                style={{ flex: 1, resize: "vertical", minHeight: 0 }}
              />
            </label>
            {row(
              p.font,
              p.fontTip,
              <select
                className="le-input"
                value={text_.font ?? ""}
                onChange={(e) => patchText({ font: e.target.value || undefined })}
                style={{ flex: 1 }}
              >
                <option value="">{p.defaultFont}</option>
                {(text.fonts ?? []).map((f) => (
                  <option key={f} value={f}>
                    {f}
                  </option>
                ))}
              </select>
            )}
            {row(
              p.fontSize,
              p.fontSizeTip,
              <input
                type="number"
                className="le-num"
                min={4}
                max={512}
                value={text_.fontSize ?? 48}
                onChange={(e) => {
                  const v = Number(e.target.value);
                  if (!Number.isFinite(v) || v <= 0) return; // 字号必须手动给出：空/非法不写入，保留当前值
                  patchText({ fontSize: Math.min(512, Math.max(4, Math.round(v))) });
                }}
                style={{ flex: 1 }}
              />
            )}
            <TextEffectFields value={text_} onPatch={patchText} variant="panel" />
            {row(
              p.style,
              p.styleTip,
              <>
                <label style={{ display: "flex", alignItems: "center", gap: 3 }}>
                  <input type="checkbox" checked={!!text_.bold} onChange={(e) => patchText({ bold: e.target.checked })} />
                  <b>B</b>
                </label>
                <label style={{ display: "flex", alignItems: "center", gap: 3 }}>
                  <input type="checkbox" checked={!!text_.italic} onChange={(e) => patchText({ italic: e.target.checked })} />
                  <i>I</i>
                </label>
              </>
            )}
            {row(
              p.spacing,
              p.spacingTip,
              <>
                <input
                  type="number"
                  className="le-num"
                  title={p.letterSpacingTip}
                  step={0.01}
                  min={-0.5}
                  max={2}
                  value={text_.letterSpacing ?? 0}
                  onChange={(e) => patchText({ letterSpacing: Math.min(2, Math.max(-0.5, Number(e.target.value) || 0)) })}
                  style={{ width: 56 }}
                />
                <input
                  type="number"
                  className="le-num"
                  title={p.lineHeightTip}
                  step={0.05}
                  min={0.8}
                  max={4}
                  value={text_.lineHeight ?? 1.3}
                  onChange={(e) => patchText({ lineHeight: Math.min(4, Math.max(0.8, Number(e.target.value) || 1.3)) })}
                  style={{ width: 56 }}
                />
              </>
            )}
            {row(
              p.hAlign,
              p.hAlignTip,
              <>
                {H_ALIGN_OPTIONS.map((key) => (
                  <label key={key} style={{ display: "flex", alignItems: "center", gap: 2 }}>
                    <input
                      type="radio"
                      name="le-text-halign"
                      checked={(text_.hAlign ?? "left") === key}
                      onChange={() => patchText({ hAlign: key })}
                    />
                    <span>{p.hAlignOptions[key]}</span>
                  </label>
                ))}
              </>
            )}
            {row(
              p.vAlign,
              p.vAlignTip,
              <>
                {V_ALIGN_OPTIONS.map((key) => (
                  <label key={key} style={{ display: "flex", alignItems: "center", gap: 2 }}>
                    <input
                      type="radio"
                      name="le-text-valign"
                      checked={(text_.vAlign ?? "top") === key}
                      onChange={() => patchText({ vAlign: key })}
                    />
                    <span>{p.vAlignOptions[key]}</span>
                  </label>
                ))}
              </>
            )}
            {row(
              p.box,
              p.boxTip,
              <>
                <BoxNumField label="X" value={box.x} onCommit={(v) => patchText({ box: { ...box, x: v ?? box.x } })} />
                <BoxNumField label="Y" value={box.y} onCommit={(v) => patchText({ box: { ...box, y: v ?? box.y } })} />
                <BoxNumField label={p.boxWidth} value={box.w} allowAuto onCommit={(v) => patchText({ box: { ...box, w: v } })} />
                <BoxNumField label={p.boxHeight} value={box.h} allowAuto onCommit={(v) => patchText({ box: { ...box, h: v } })} />
              </>
            )}
            {text_.fit && <FitNotice fit={text_.fit} />}
          </div>
          {row(p.text, p.textTip, button("layer.rasterizeText", p.rasterizeText))}
        </>
      )}
      {kind === "curve" && row(p.curve, p.curveTip, button("layer.editCurve", p.editCurve))}
      {layer.hasMask &&
        row(
          p.mask,
          p.maskTip,
          <>
            <CommandButton
              command={requireCommand(commands, "layer.mask.edit")}
              className="le-pp-btn"
              label={requireCommand(commands, "layer.mask.edit").checked ? p.exitMaskEdit : p.editMask}
            />
            <CommandButton
              command={requireCommand(commands, "layer.mask.enabled")}
              className="le-pp-btn"
              label={requireCommand(commands, "layer.mask.enabled").checked ? p.disableMask : p.enableMask}
            />
            {button("layer.mask.remove", p.removeMask)}
          </>
        )}
      {kind === "text" && !text && (
        <div className="le-pp-empty">{p.textUnavailable}</div>
      )}
    </div>
  );
}

/**
 * 文字框的一个数值框：失焦或回车提交。allowAuto 时清空 = null（按墨迹尺寸）；否则清空/非法/非正数回退原值。
 * 草稿文本只在本控件内，提交后以后端回写的框为准（value 变了就同步草稿）。
 */
function BoxNumField(props: {
  label: string;
  value: number | null | undefined;
  /** 允许留空（= null，按墨迹尺寸）；只用于框的宽/高。 */
  allowAuto?: boolean;
  onCommit: (v: number | null) => void;
}) {
  const m = useMessages();
  const { label, value, allowAuto = false, onCommit } = props;
  const shown = value == null ? "" : String(Math.round(value));
  const [draft, setDraft] = useState(shown);
  useEffect(() => setDraft(shown), [shown]);
  const commit = () => {
    const trimmed = draft.trim();
    if (trimmed === "") {
      if (allowAuto) onCommit(null);
      else setDraft(shown);
      return;
    }
    const v = Number(trimmed);
    // 宽/高必须为正；x/y 任意有限数
    if (!Number.isFinite(v) || (allowAuto && v <= 0)) {
      setDraft(shown);
      return;
    }
    onCommit(Math.round(v));
  };
  return (
    <label style={{ display: "flex", alignItems: "center", gap: 2 }}>
      <span>{label}</span>
      <input
        type="number"
        className="le-num"
        style={{ width: 62 }}
        placeholder={allowAuto ? m.layerEditorPanels.propertiesPanel.autoSize : undefined}
        value={draft}
        onChange={(e) => setDraft(e.target.value)}
        onBlur={commit}
        onKeyDown={(e) => {
          if (e.key === "Enter") (e.target as HTMLInputElement).blur();
        }}
      />
    </label>
  );
}

/** 超框提示：墨迹与框的尺寸；有方向超出时红字列出超出像素（不自动缩放，由人调字号或框）。 */
function FitNotice({ fit }: { fit: TextFit }) {
  const m = useMessages();
  const p = m.layerEditorPanels.propertiesPanel;
  const over: string[] = [];
  if (fit.overLeft > 0) over.push(fmt(p.fitOverLeft, { n: fit.overLeft }));
  if (fit.overRight > 0) over.push(fmt(p.fitOverRight, { n: fit.overRight }));
  if (fit.overTop > 0) over.push(fmt(p.fitOverTop, { n: fit.overTop }));
  if (fit.overBottom > 0) over.push(fmt(p.fitOverBottom, { n: fit.overBottom }));
  const size = fmt(p.fitSize, { inkW: fit.inkW, inkH: fit.inkH, boxW: fit.boxW, boxH: fit.boxH });
  return (
    <div className="le-pp-info" style={{ color: over.length > 0 ? "#ffb4a6" : undefined }}>
      {over.length > 0 ? fmt(p.fitOverflow, { over: over.join(p.fitListSeparator), size }) : fmt(p.fitInside, { size })}
    </div>
  );
}
