import type { ReactNode } from "react";
import { useMessages } from "../../i18n/useMessages";
import type { EditorTool } from "./useEditorLoop";
import { TextEffectFields } from "./TextEffectFields";
import { ToolModeSwitch } from "./tools/ToolModeSwitch";
import { groupOfMode, type ToolModeId } from "./tools/toolGroups";

export interface EditorOptionsBarProps {
  /** 常驻工具（模式开关、参数显隐都看它） */
  tool: EditorTool;
  onPickMode: (mode: ToolModeId) => void;

  /** 选区边缘口径（椭圆选框用）：硬切 = 非选即不选；柔化 = 边缘带半透明过渡 */
  soft: boolean;
  onChangeSoft: (soft: boolean) => void;

  /** 网格吸附开着时的格距 / 偏移 */
  grid: { enabled: boolean; cell: number; ox: number; oy: number };
  onUpdateGrid: (patch: Partial<{ enabled: boolean; cell: number; ox: number; oy: number }>) => void;

  /** 文字工具（T）的落点参数：落层用，改参在属性面板「文字」组（同一份状态）。 */
  text?: {
    options: import("./useTextLayer").TextToolOptions;
    fonts: string[] | null;
    onPatch: (patch: Partial<import("./useTextLayer").TextToolOptions>) => void;
  };

  /**
   * 画布叠加框的显隐开关（MOSS 框 / 拆层框 / 待审候选，三类互相独立）。
   * 拆层框与待审候选只在有拆层作业时传入，不传则不渲染对应按钮。
   * 状态在容器里（MOSS 框与拆层框按 localStorage 记住选择），这里只回调。
   */
  overlays?: {
    moss: { visible: boolean; onToggle: () => void };
    split?: { visible: boolean; onToggle: () => void };
    candidates?: { visible: boolean; onToggle: () => void };
  };
}

const clampInt = (raw: string, min: number, max: number) => Math.min(max, Math.max(min, Math.round(Number(raw) || min)));

/**
 * 选项栏：**当前工具**的模式开关与全部参数，一个参数只在这里出现一处（左栏不再重复）。
 * 纯展示组件：状态都在容器里，这里只回调。
 */
export function EditorOptionsBar({
  tool,
  onPickMode,
  soft,
  onChangeSoft,
  grid,
  onUpdateGrid,
  text,
  overlays,
}: EditorOptionsBarProps) {
  const t = useMessages().layerEditor;
  const group = groupOfMode(tool);
  const mode = group?.modes.find((m) => m.id === tool);
  const ov = t.optionsBar.splitOverlays;

  const num = (label: string, title: string, value: number, min: number, max: number, on: (v: number) => void) => (
    <label className="le-opt-field" title={title}>
      <span>{label}</span>
      <input
        type="number"
        className="le-num"
        min={min}
        max={max}
        value={value}
        onChange={(e) => on(clampInt(e.target.value, min, max))}
      />
    </label>
  );
  const section = (key: string, children: ReactNode) => (
    <div key={key} className="le-opt-group">
      {children}
    </div>
  );

  return (
    // 外层只做定位上下文：开关组要落在**屏幕水平中段**，不能跟着选项栏的横向滚动跑
    <div style={{ position: "relative", alignSelf: "stretch" }}>
      <div className="le-options-bar">
        <div className="le-opt-tool">
          <span className="le-opt-tool-icon" aria-hidden>
            {mode?.icon ?? group?.icon}
          </span>
          <span>{group?.title ?? tool}</span>
        </div>

        {group && <ToolModeSwitch group={group} activeMode={tool} onPickMode={onPickMode} />}

      {tool === "text" && text &&
        section(
          "text",
          <>
            <label className="le-opt-field" title={t.optionsBar.fontTitle}>
              <span>{t.optionsBar.font}</span>
              <select
                className="le-input"
                value={text.options.font ?? ""}
                onChange={(e) => text.onPatch({ font: e.target.value || undefined })}
              >
                <option value="">{t.optionsBar.defaultFont}</option>
                {(text.fonts ?? []).map((f) => (
                  <option key={f} value={f}>
                    {f}
                  </option>
                ))}
              </select>
            </label>
            <label className="le-opt-field" title={t.optionsBar.fontSizeTitle}>
              <span>{t.optionsBar.fontSize}</span>
              <input
                type="number"
                className="le-num"
                min={4}
                max={512}
                value={text.options.fontSize}
                onChange={(e) => {
                  const v = Number(e.target.value);
                  if (!Number.isFinite(v) || v <= 0) return; // 字号必须手动给出：空/非法不写入，保留当前值
                  text.onPatch({ fontSize: Math.min(512, Math.max(4, Math.round(v))) });
                }}
              />
            </label>
            <label className="le-opt-field" title={t.optionsBar.hAlignTitle}>
              <span>{t.optionsBar.hAlign}</span>
              <select
                className="le-input"
                value={text.options.hAlign}
                onChange={(e) => text.onPatch({ hAlign: e.target.value as "left" | "center" | "right" })}
              >
                <option value="left">{t.optionsBar.alignLeft}</option>
                <option value="center">{t.optionsBar.alignCenter}</option>
                <option value="right">{t.optionsBar.alignRight}</option>
              </select>
            </label>
            <label className="le-opt-field" title={t.optionsBar.vAlignTitle}>
              <span>{t.optionsBar.vAlign}</span>
              <select
                className="le-input"
                value={text.options.vAlign}
                onChange={(e) => text.onPatch({ vAlign: e.target.value as "top" | "middle" | "bottom" })}
              >
                <option value="top">{t.optionsBar.alignTop}</option>
                <option value="middle">{t.optionsBar.alignCenter}</option>
                <option value="bottom">{t.optionsBar.alignBottom}</option>
              </select>
            </label>
            <TextEffectFields value={text.options} onPatch={text.onPatch} variant="bar" />
            <label className="le-opt-check" title={t.optionsBar.boldTitle}>
              <input type="checkbox" checked={!!text.options.bold} onChange={(e) => text.onPatch({ bold: e.target.checked })} />
              <span>
                <b>B</b>
              </span>
            </label>
            <label className="le-opt-check" title={t.optionsBar.italicTitle}>
              <input type="checkbox" checked={!!text.options.italic} onChange={(e) => text.onPatch({ italic: e.target.checked })} />
              <span>
                <i>I</i>
              </span>
            </label>
            <span style={{ color: "#8a8f9c", fontSize: "var(--fs-xs)" }}>{t.optionsBar.textHint}</span>
          </>
        )}

      {tool === "ellipse" &&
        section(
          "edge",
          <>
            <span title={t.optionsBar.edgeTitle}>{t.optionsBar.edge}</span>
            <button type="button" className={!soft ? "on" : undefined} onClick={() => onChangeSoft(false)}>
              {t.optionsBar.hardCut}
            </button>
            <button type="button" className={soft ? "on" : undefined} onClick={() => onChangeSoft(true)}>
              {t.optionsBar.soften}
            </button>
          </>
        )}

      {grid.enabled &&
        section(
          "grid",
          <>
            {num(t.optionsBar.gridCell, t.optionsBar.gridCellTitle, grid.cell, 1, 4096, (v) => onUpdateGrid({ cell: v }))}
            <label className="le-opt-field" title={t.optionsBar.offsetXTitle}>
              <span>{t.optionsBar.offsetX}</span>
              <input
                type="number"
                className="le-num"
                value={grid.ox}
                onChange={(e) => onUpdateGrid({ ox: Math.round(Number(e.target.value) || 0) })}
              />
            </label>
            <label className="le-opt-field" title={t.optionsBar.offsetYTitle}>
              <span>{t.optionsBar.offsetY}</span>
              <input
                type="number"
                className="le-num"
                value={grid.oy}
                onChange={(e) => onUpdateGrid({ oy: Math.round(Number(e.target.value) || 0) })}
              />
            </label>
          </>
        )}
      </div>

      {/* 画布叠加框显隐（顶栏中段，屏幕水平中段定位）：MOSS 框 / 拆层框 / 待审候选，三类互相独立。
          挂在滚动条外层（不随选项栏横向滚动跑掉），水平居中于整条顶栏。 */}
      {overlays && (
        <div
          className="le-opt-group"
          style={{
            position: "absolute",
            left: "50%",
            top: 0,
            bottom: 0,
            transform: "translateX(-50%)",
            // 自带底色：选项栏滚过来的文字不会与本组叠在一起
            background: "var(--pop-bg)",
            paddingLeft: 10,
            paddingRight: 10,
          }}
        >
          <div className="le-mode-switch">
            <button
              type="button"
              className={`le-mode${overlays.moss.visible ? " on" : ""}`}
              aria-pressed={overlays.moss.visible}
              title={ov.mossTitle}
              aria-label={ov.mossTitle}
              onClick={overlays.moss.onToggle}
            >
              <span className="le-mode-label">{ov.moss}</span>
            </button>
            {overlays.split && (
              <button
                type="button"
                className={`le-mode${overlays.split.visible ? " on" : ""}`}
                aria-pressed={overlays.split.visible}
                title={ov.splitTitle}
                aria-label={ov.splitTitle}
                onClick={overlays.split.onToggle}
              >
                <span className="le-mode-label">{ov.split}</span>
              </button>
            )}
            {overlays.candidates && (
              <button
                type="button"
                className={`le-mode${overlays.candidates.visible ? " on" : ""}`}
                aria-pressed={overlays.candidates.visible}
                title={ov.candidatesTitle}
                aria-label={ov.candidatesTitle}
                onClick={overlays.candidates.onToggle}
              >
                <span className="le-mode-label">{ov.candidates}</span>
              </button>
            )}
          </div>
        </div>
      )}
    </div>
  );
}
