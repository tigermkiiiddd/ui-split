import type { ReactNode } from "react";
import { fmt } from "../../i18n/format";
import { useMessages } from "../../i18n/useMessages";
import type { GlowSpec, PaintSpec, ShadowSpec, StrokeSpec } from "../../image/layerDoc";
import {
  MIN_GRADIENT_STOPS,
  addStop,
  defaultGlow,
  defaultShadow,
  defaultStroke,
  removeStop,
  setPaintAngle,
  setStopColor,
  setStopOffset,
  solidPaint,
  switchPaintType,
} from "../../image/textEffects";

/** 文字效果值（填充/描边/外发光/投影）：选项栏的工具参数与属性面板的图层属性同一形状。 */
export interface TextEffectValues {
  fill?: PaintSpec;
  stroke?: StrokeSpec | null;
  glow?: GlowSpec | null;
  shadow?: ShadowSpec | null;
}

const SWATCH = { width: 28, height: 22, padding: 0, border: "none", background: "none" } as const;

/** 数值输入的夹取：非法输入回落到 fallback（不静默写进 NaN）。 */
function num(raw: string, min: number, max: number, fallback: number): number {
  const v = Number(raw);
  return Number.isFinite(v) ? Math.min(max, Math.max(min, v)) : fallback;
}

/**
 * 文字效果控件：填充（纯色/渐变）、描边、外发光、投影。
 * 选项栏与属性面板共用这一份控件与口径；只改属性，文字的绘制永远在后端（这里不画任何东西）。
 * variant 只决定外壳（选项栏 le-opt-* / 属性面板 le-pp-row），控件本身不分叉。
 */
export function TextEffectFields(props: {
  value: TextEffectValues;
  onPatch: (patch: Partial<TextEffectValues>) => void;
  variant: "bar" | "panel";
}) {
  const m = useMessages().layerEditor;
  const { value, onPatch, variant } = props;
  const fill = value.fill ?? solidPaint("#ffffff");
  const stroke = value.stroke ?? null;
  const glow = value.glow ?? null;
  const shadow = value.shadow ?? null;

  const field = (label: string, title: string, children: ReactNode) =>
    variant === "bar" ? (
      <label className="le-opt-field" title={title}>
        <span>{label}</span>
        {children}
      </label>
    ) : (
      <div className="le-pp-row" title={title}>
        <span className="le-label">{label}</span>
        {children}
      </div>
    );

  return (
    <>
      {field(
        m.textEffect.fill,
        m.textEffect.fillTitle,
        <PaintControls paint={fill} onChange={(p) => onPatch({ fill: p })} />
      )}
      {field(
        m.textEffect.stroke,
        m.textEffect.strokeTitle,
        <>
          <input
            type="checkbox"
            checked={stroke != null}
            onChange={(e) => onPatch({ stroke: e.target.checked ? defaultStroke() : null })}
            title={m.textEffect.strokeOn}
          />
          {stroke && (
            <>
              <input
                type="number"
                className="le-num"
                title={m.textEffect.strokeWidth}
                min={0}
                max={200}
                step={1}
                value={stroke.width}
                onChange={(e) => onPatch({ stroke: { ...stroke, width: num(e.target.value, 0, 200, stroke.width) } })}
                style={{ width: 46 }}
              />
              <PaintControls
                paint={stroke.fill ?? solidPaint("#000000")}
                onChange={(p) => onPatch({ stroke: { ...stroke, fill: p } })}
              />
            </>
          )}
        </>
      )}
      {field(
        m.textEffect.glow,
        m.textEffect.glowTitle,
        <>
          <input
            type="checkbox"
            checked={glow != null}
            onChange={(e) => onPatch({ glow: e.target.checked ? defaultGlow() : null })}
            title={m.textEffect.glowOn}
          />
          {glow && (
            <>
              <input
                type="color"
                title={m.textEffect.glowColor}
                value={glow.color}
                onChange={(e) => onPatch({ glow: { ...glow, color: e.target.value } })}
                style={SWATCH}
              />
              <input
                type="number"
                className="le-num"
                title={m.textEffect.glowSize}
                min={0}
                max={200}
                step={1}
                value={glow.size}
                onChange={(e) => onPatch({ glow: { ...glow, size: num(e.target.value, 0, 200, glow.size) } })}
                style={{ width: 46 }}
              />
              <input
                type="number"
                className="le-num"
                title={m.textEffect.opacityRange}
                min={0}
                max={1}
                step={0.05}
                value={glow.opacity ?? 1}
                onChange={(e) => onPatch({ glow: { ...glow, opacity: num(e.target.value, 0, 1, glow.opacity ?? 1) } })}
                style={{ width: 46 }}
              />
            </>
          )}
        </>
      )}
      {field(
        m.textEffect.shadow,
        m.textEffect.shadowTitle,
        <>
          <input
            type="checkbox"
            checked={shadow != null}
            onChange={(e) => onPatch({ shadow: e.target.checked ? defaultShadow() : null })}
            title={m.textEffect.shadowOn}
          />
          {shadow && (
            <>
              <input
                type="color"
                title={m.textEffect.shadowColor}
                value={shadow.color}
                onChange={(e) => onPatch({ shadow: { ...shadow, color: e.target.value } })}
                style={SWATCH}
              />
              <input
                type="number"
                className="le-num"
                title={m.textEffect.offsetX}
                step={1}
                value={shadow.offsetX}
                onChange={(e) => onPatch({ shadow: { ...shadow, offsetX: num(e.target.value, -512, 512, shadow.offsetX) } })}
                style={{ width: 46 }}
              />
              <input
                type="number"
                className="le-num"
                title={m.textEffect.offsetY}
                step={1}
                value={shadow.offsetY}
                onChange={(e) => onPatch({ shadow: { ...shadow, offsetY: num(e.target.value, -512, 512, shadow.offsetY) } })}
                style={{ width: 46 }}
              />
              <input
                type="number"
                className="le-num"
                title={m.textEffect.blurHard}
                min={0}
                max={200}
                step={1}
                value={shadow.blur}
                onChange={(e) => onPatch({ shadow: { ...shadow, blur: num(e.target.value, 0, 200, shadow.blur) } })}
                style={{ width: 46 }}
              />
              <input
                type="number"
                className="le-num"
                title={m.textEffect.opacityRange}
                min={0}
                max={1}
                step={0.05}
                value={shadow.opacity ?? 1}
                onChange={(e) => onPatch({ shadow: { ...shadow, opacity: num(e.target.value, 0, 1, shadow.opacity ?? 1) } })}
                style={{ width: 46 }}
              />
            </>
          )}
        </>
      )}
    </>
  );
}

/** 画笔控件：纯色（一个色块）或渐变（每段一个色块 + 角度）。段数由数据决定，不在这里写死两段。 */
function PaintControls(props: { paint: PaintSpec; onChange: (p: PaintSpec) => void }) {
  const m = useMessages().layerEditor;
  const { paint, onChange } = props;
  return (
    <>
      <select
        className="le-input"
        title={m.textEffect.fillTypeTitle}
        value={paint.type}
        onChange={(e) => onChange(switchPaintType(paint, e.target.value === "linear" ? "linear" : "solid"))}
      >
        <option value="solid">{m.textEffect.solid}</option>
        <option value="linear">{m.textEffect.linear}</option>
      </select>
      {paint.type === "solid" ? (
        <input
          type="color"
          title={m.textEffect.color}
          value={paint.color}
          onChange={(e) => onChange({ type: "solid", color: e.target.value })}
          style={SWATCH}
        />
      ) : (
        <>
          {paint.stops.map((s, i) => (
            <span key={i} style={{ display: "inline-flex", alignItems: "center", gap: 3 }}>
              <input
                type="color"
                title={fmt(m.textEffect.stopColor, { n: i + 1 })}
                value={s.color}
                onChange={(e) => onChange(setStopColor(paint, i, e.target.value))}
                style={SWATCH}
              />
              <input
                type="number"
                className="le-num"
                title={fmt(m.textEffect.stopOffset, { n: i + 1 })}
                min={0}
                max={1}
                step={0.05}
                value={s.offset}
                onChange={(e) => onChange(setStopOffset(paint, i, num(e.target.value, 0, 1, s.offset)))}
                style={{ width: 46 }}
              />
              <button
                type="button"
                title={fmt(m.textEffect.removeStop, { n: i + 1, min: MIN_GRADIENT_STOPS })}
                disabled={paint.stops.length <= MIN_GRADIENT_STOPS}
                onClick={() => onChange(removeStop(paint, i))}
              >
                −
              </button>
            </span>
          ))}
          <button type="button" title={m.textEffect.addStopTitle} onClick={() => onChange(addStop(paint))}>
            {m.textEffect.addStop}
          </button>
          <input
            type="number"
            className="le-num"
            title={m.textEffect.angle}
            min={0}
            max={360}
            step={1}
            value={paint.angle ?? 90}
            onChange={(e) => onChange(setPaintAngle(paint, num(e.target.value, 0, 360, paint.angle ?? 90)))}
            style={{ width: 52 }}
          />
        </>
      )}
    </>
  );
}
