import { useEffect, useState } from "react";
import { fmt } from "../../../../i18n/format";
import { useMessages } from "../../../../i18n/useMessages";
import { fontsList, loadFonts } from "../../../../image/fonts";
import type { TextParams } from "../../../../image/layerDoc";
import type { UiSplitElementView, UiSplitTextRebuildParams } from "../../useUiSplitJob";

function defaultFontSize(e: UiSplitElementView): number {
  return Math.max(12, Math.round(e.bbox.h * 0.72));
}

function solidColorOf(t?: TextParams | null): string {
  const f = t?.fill;
  if (f && f.type === "solid" && typeof f.color === "string" && /^#[0-9a-fA-F]{6}/.test(f.color)) {
    return f.color.slice(0, 7);
  }
  return "#FFFFFF";
}

/**
 * 普通文字元素（extractable=false）的手工操作区：
 * 1) 「移除→文字图层」：调用后端 edit（按 bbox 移除底图文字）→ 等任务完成 → applyTask 贴回底图 → text 渲染落层；
 * 2) 「仅重建文字」：跳过底图移除，直接调用 POST /api/ui-split/text 按参数重建文字图层（用于重试/微调 taskId 为空的文字 attempt）。
 */
export function UiSplitTextForm({
  element: e,
  screenId,
  existingText,
  underlayDoneNames = [],
  onRemoveAndRebuildText,
  onRebuildText,
}: {
  element: UiSplitElementView;
  screenId?: string;
  existingText?: TextParams | null;
  /** 本文字框下方已采用落层的元素名（若非空，说明该文字所在底板已独立成层，edit 只会改最底层背景）。 */
  underlayDoneNames?: string[];
  onRemoveAndRebuildText: (elementId: string, params: UiSplitTextRebuildParams) => Promise<void>;
  onRebuildText?: (elementId: string, params: UiSplitTextRebuildParams) => Promise<void>;
}) {
  const m = useMessages();
  const t = m.layerEditorPanels.uiSplit.textForm;
  const [content, setContent] = useState(() => existingText?.content ?? (e.text || e.name));
  const [font, setFont] = useState(() => existingText?.font ?? "");
  const [fontSize, setFontSize] = useState(() => existingText?.fontSize ?? defaultFontSize(e));
  const [color, setColor] = useState(() => solidColorOf(existingText));
  const [removePrompt, setRemovePrompt] = useState(() =>
    fmt(t.defaultRemovePrompt, { text: (existingText?.content ?? (e.text || e.name)).trim() })
  );
  const [removeEdited, setRemoveEdited] = useState(false);
  const [fonts, setFonts] = useState<string[] | null>(() => fontsList());
  const [busyMode, setBusyMode] = useState<"full" | "text" | null>(null);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    if (!screenId || screenId === "default" || fonts) return;
    let alive = true;
    void loadFonts(screenId).then(() => {
      if (alive) setFonts(fontsList());
    });
    return () => {
      alive = false;
    };
  }, [screenId, fonts]);

  useEffect(() => {
    const nextContent = existingText?.content ?? (e.text || e.name);
    setContent(nextContent);
    setFont(existingText?.font ?? "");
    setFontSize(existingText?.fontSize ?? defaultFontSize(e));
    setColor(solidColorOf(existingText));
    setRemovePrompt(fmt(t.defaultRemovePrompt, { text: nextContent.trim() }));
    setRemoveEdited(false);
    setError(null);
  }, [e.id, e.text, e.name, e.bbox.h, existingText, t.defaultRemovePrompt]);

  const inFlight = e.liveState === "running";
  const hasTextAttempt = e.state === "done" || e.attempts.some((a) => a.op === "text");
  const disabled = busyMode !== null || inFlight || content.trim().length === 0 || !Number.isFinite(fontSize) || fontSize <= 0;

  const buildParams = (): UiSplitTextRebuildParams => ({
    content: content.trim(),
    font: font || undefined,
    fontSize,
    color,
    removePrompt: removePrompt.trim(),
    preserve: existingText,
  });

  const runFull = async () => {
    if (disabled) return;
    setBusyMode("full");
    setError(null);
    try {
      await onRemoveAndRebuildText(e.id, buildParams());
    } catch (err) {
      setError(err instanceof Error ? err.message : String(err));
    } finally {
      setBusyMode(null);
    }
  };

  const runTextOnly = async () => {
    if (!onRebuildText || disabled) return;
    setBusyMode("text");
    setError(null);
    try {
      await onRebuildText(e.id, buildParams());
    } catch (err) {
      setError(err instanceof Error ? err.message : String(err));
    } finally {
      setBusyMode(null);
    }
  };

  return (
    <div className="ui-split-extract">
      <div className="ui-split-extract-note">{t.hint}</div>
      {underlayDoneNames.length > 0 && (
        <div className="ui-split-extract-note">
          {fmt(t.underlayExtractedNote, { names: underlayDoneNames.join(m.layerEditorPanels.uiSplit.listSeparator) })}
        </div>
      )}
      <label className="ui-split-extract-field">
        <span>{t.contentLabel}</span>
        <input
          type="text"
          className="ui-split-text-input"
          value={content}
          disabled={busyMode !== null}
          onChange={(ev) => {
            const v = ev.target.value;
            setContent(v);
            if (!removeEdited) {
              setRemovePrompt(fmt(t.defaultRemovePrompt, { text: v.trim() }));
            }
          }}
        />
      </label>
      <label className="ui-split-extract-field">
        <span>{t.removePromptLabel}</span>
        <textarea
          rows={2}
          value={removePrompt}
          disabled={busyMode !== null}
          onChange={(ev) => {
            setRemoveEdited(true);
            setRemovePrompt(ev.target.value);
          }}
        />
      </label>
      <label className="ui-split-extract-field">
        <span>{t.fontLabel}</span>
        <select
          className="ui-split-text-input"
          value={font}
          disabled={busyMode !== null}
          onChange={(ev) => setFont(ev.target.value)}
        >
          <option value="">{t.defaultFont}</option>
          {(fonts ?? []).map((f) => (
            <option key={f} value={f}>
              {f}
            </option>
          ))}
        </select>
      </label>
      <div className="ui-split-text-row">
        <label className="ui-split-extract-field ui-split-text-size">
          <span>{t.fontSizeLabel}</span>
          <input
            type="number"
            className="ui-split-text-input"
            min={6}
            max={512}
            value={fontSize}
            disabled={busyMode !== null}
            onChange={(ev) => setFontSize(Number(ev.target.value))}
          />
        </label>
        <label className="ui-split-extract-field ui-split-text-color">
          <span>{t.colorLabel}</span>
          <input
            type="color"
            className="ui-split-text-color-input"
            value={color}
            disabled={busyMode !== null}
            onChange={(ev) => setColor(ev.target.value)}
          />
        </label>
      </div>
      <div className="ui-split-extract-actions ui-split-text-actions">
        {onRebuildText && (
          <button
            type="button"
            className="ui-split-text-secondary"
            disabled={disabled}
            title={t.rebuildOnlyTip}
            onClick={() => void runTextOnly()}
          >
            {busyMode === "text" ? t.rebuildingText : t.rebuildOnly}
          </button>
        )}
        <button
          type="button"
          className="ui-split-extract-go"
          disabled={disabled}
          title={hasTextAttempt ? t.redoFullTip : t.fullTip}
          onClick={() => void runFull()}
        >
          {busyMode === "full"
            ? t.runningFull
            : inFlight
              ? t.inFlight
              : hasTextAttempt
                ? t.redoFull
                : t.runFull}
        </button>
      </div>
      {error && (
        <div className="ui-split-extract-error" role="alert">
          {error}
        </div>
      )}
    </div>
  );
}
