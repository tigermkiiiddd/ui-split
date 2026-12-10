import { useEffect, useState } from "react";
import { isPanelItem, type LayoutDoc, type LayoutItem } from "../../../image/mossJson";
import { loadMossLayoutPresets, mossLayoutPresets } from "../../../graph/mossLayoutPresets";
import { useMessages } from "../../../i18n/useMessages";
import type { MossBoxesState } from "./useMossBoxes";

/**
 * MOSS 框的侧栏面板（面板坞里）：加块 · 选中块的 id / 类型 / 外观 / 逐字 · 删除 · 上下层；
 * 未选中块时显示「整张图」：整图描述（summary.caption）与画风（style，词库下拉）。
 */
export function MossBoxPanel({ doc, state }: { doc: LayoutDoc; state: MossBoxesState }) {
  const j = useMessages().editors.jsonNode;
  const t = useMessages().layerEditor.plugins.mossBoxes;
  const [, setPresetsReady] = useState(false);
  useEffect(() => {
    void loadMossLayoutPresets().then(() => setPresetsReady(true));
  }, []);
  const styles = mossLayoutPresets().styles;
  const items = doc.items;
  const sel = state.selected;
  const item: LayoutItem | undefined = sel >= 0 && sel < items.length ? items[sel] : undefined;

  const kinds = [
    { kind: "object", label: "object", role: undefined },
    { kind: "character", label: "character", role: undefined },
    { kind: "text", label: "text", role: undefined },
    { kind: "panel", label: "object", role: "panel" },
  ] as const;

  return (
    <div className="json-p-fields" style={{ display: "flex", flexDirection: "column", gap: 6 }}>
      <div className="json-p-row">
        <button type="button" className="json-chip" title={j.tools.addObjectTitle} onClick={() => state.addItem("object")}>{j.tools.addObject}</button>
        <button type="button" className="json-chip" title={j.tools.addCharacterTitle} onClick={() => state.addItem("character")}>{j.tools.addCharacter}</button>
        <button type="button" className="json-chip" title={j.tools.addTextTitle} onClick={() => state.addItem("text")}>{j.tools.addText}</button>
      </div>
      {item && (
        <>
          <div className="json-p-row">
            <span className="json-p-k" title={`#${sel + 1} · ${item.id}`}>{item.id || `#${sel + 1}`}</span>
            <div className="json-chips">
              {kinds.map((k) => {
                const active = k.kind === "panel"
                  ? isPanelItem(item)
                  : item.label === k.label && item.role !== "panel";
                return (
                  <button
                    key={k.kind}
                    type="button"
                    className={"json-chip" + (active ? " on" : "")}
                    onClick={() => state.patchItem(sel, { label: k.label, role: k.role })}
                  >
                    {j.kindChip[k.kind]}
                  </button>
                );
              })}
            </div>
          </div>
          <div className="json-p-row json-p-fields">
            <span className="json-p-k">{j.field.appearance}</span>
            <textarea
              className="json-p-area"
              rows={2}
              placeholder={j.field.appearancePlaceholder}
              value={item.caption}
              onChange={(e) => state.typeItem(sel, { caption: e.target.value })}
              onBlur={state.endTyping}
            />
          </div>
          {item.label === "text" && (
            <div className="json-p-row">
              <span className="json-p-k">{j.field.text}</span>
              <input
                className="json-p-input"
                value={item.text ?? ""}
                placeholder={j.field.textPlaceholder}
                onChange={(e) => state.typeItem(sel, { text: e.target.value })}
                onBlur={state.endTyping}
              />
            </div>
          )}
          <div className="json-p-row">
            <button type="button" className="json-chip" title={j.tools.removeTitle} onClick={() => state.removeItem(sel)}>{j.tools.remove}</button>
            <button type="button" className="json-chip" title={j.tools.moveUpTitle} onClick={() => state.moveLayer(1)}>↑</button>
            <button type="button" className="json-chip" title={j.tools.moveDownTitle} onClick={() => state.moveLayer(-1)}>↓</button>
          </div>
        </>
      )}
      {!item && (
        <>
          <div className="json-p-row">
            <span className="json-p-k">{t.wholeImage}</span>
          </div>
          <div className="json-p-row json-p-fields">
            <span className="json-p-k">{t.caption}</span>
            <textarea
              className="json-p-area"
              rows={3}
              placeholder={t.captionPlaceholder}
              value={doc.summary.caption}
              onChange={(e) => state.typeDoc({ summary: { ...doc.summary, caption: e.target.value } })}
              onBlur={state.endTyping}
            />
          </div>
          <div className="json-p-row">
            <span className="json-p-k">{t.style}</span>
            <select
              className="json-p-input"
              value={doc.style ?? ""}
              onChange={(e) => state.patchDoc({ style: e.target.value || undefined })}
            >
              <option value="">{t.styleNone}</option>
              {styles.map((s) => (
                <option key={s.value} value={s.value}>{s.label}</option>
              ))}
            </select>
          </div>
        </>
      )}
    </div>
  );
}
