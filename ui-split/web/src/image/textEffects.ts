/**
 * 文字效果属性模型（纯函数，可单测）：填充/描边的画笔切换与色段编辑、外发光/投影的默认值、
 * 文字框平移、渲染请求的线上形态。
 *
 * 口径（与后端 TextRender 同源，改动两边一起看）：
 * - 文字**只有后端一处渲染与放置**（渲染 + 按文字框/对齐得层位置），这里不画任何东西、不算对齐；
 * - 描边/外发光/投影 = null 即关闭；渐变至少两段，位置 0..1 递增；
 * - fit（超框报告）是后端回写的派生量，不随渲染请求回传（toRenderAttrs 去掉）。
 */

import type { EditorLayer, GradientStop, GlowSpec, PaintSpec, ShadowSpec, StrokeSpec, TextParams } from "./layerDoc";

export type PaintType = PaintSpec["type"];

/** 渐变缺省角度：90 = 从上到下（文字最常见的竖向渐变）。 */
export const DEFAULT_GRADIENT_ANGLE = 90;

export function solidPaint(color: string): PaintSpec {
  return { type: "solid", color };
}

/** 画笔的代表色：纯色即自身，渐变取首段（色块与回退显示用）。 */
export function primaryColor(p: PaintSpec): string {
  if (p.type === "solid") return p.color;
  return p.stops[0]?.color ?? "#ffffff";
}

/**
 * 切换填充类型。纯色→渐变：两段都取原色（用户再改）；渐变→纯色：取首段。
 * 同类型原样返回，避免无谓的属性变化。
 */
export function switchPaintType(p: PaintSpec, type: PaintType): PaintSpec {
  if (p.type === type) return p;
  const c = primaryColor(p);
  if (type === "solid") return { type: "solid", color: c };
  return {
    type: "linear",
    angle: DEFAULT_GRADIENT_ANGLE,
    stops: [
      { offset: 0, color: c },
      { offset: 1, color: c },
    ],
  };
}

/** 改渐变第 index 段颜色（不可变）。纯色原样返回。 */
export function setStopColor(p: PaintSpec, index: number, color: string): PaintSpec {
  if (p.type !== "linear") return p;
  const stops: GradientStop[] = p.stops.map((s, i) => (i === index ? { ...s, color } : s));
  return { ...p, stops };
}

/** 改渐变角度（不可变）。纯色原样返回。 */
export function setPaintAngle(p: PaintSpec, angle: number): PaintSpec {
  if (p.type !== "linear") return p;
  return { ...p, angle };
}

/** 渐变最少段数：删段不得低于它（与后端校验一致）。 */
export const MIN_GRADIENT_STOPS = 2;

/** 加段：插在最后两段之间，位置取中点，颜色取前段。纯色或不足两段原样返回。 */
export function addStop(p: PaintSpec): PaintSpec {
  if (p.type !== "linear" || p.stops.length < MIN_GRADIENT_STOPS) return p;
  const i = p.stops.length - 1;
  const a = p.stops[i - 1];
  const b = p.stops[i];
  const stops: GradientStop[] = [
    ...p.stops.slice(0, i),
    { offset: (a.offset + b.offset) / 2, color: a.color },
    ...p.stops.slice(i),
  ];
  return { ...p, stops };
}

/** 删段：不得少于 MIN_GRADIENT_STOPS 段，越界或纯色原样返回。 */
export function removeStop(p: PaintSpec, index: number): PaintSpec {
  if (p.type !== "linear" || p.stops.length <= MIN_GRADIENT_STOPS) return p;
  if (index < 0 || index >= p.stops.length) return p;
  return { ...p, stops: p.stops.filter((_, i) => i !== index) };
}

/**
 * 改第 index 段位置：夹在相邻段之间（保持递增不乱序），并限 0..1。非法数值原样返回。
 */
export function setStopOffset(p: PaintSpec, index: number, offset: number): PaintSpec {
  if (p.type !== "linear" || !Number.isFinite(offset)) return p;
  if (index < 0 || index >= p.stops.length) return p;
  const lo = index > 0 ? p.stops[index - 1].offset : 0;
  const hi = index < p.stops.length - 1 ? p.stops[index + 1].offset : 1;
  const v = Math.min(hi, Math.max(lo, Math.min(1, Math.max(0, offset))));
  const stops = p.stops.map((s, i) => (i === index ? { ...s, offset: v } : s));
  return { ...p, stops };
}

export function defaultStroke(): StrokeSpec {
  return { width: 4, fill: solidPaint("#000000") };
}

export function defaultGlow(): GlowSpec {
  return { color: "#ffffff", size: 8, opacity: 1 };
}

export function defaultShadow(): ShadowSpec {
  return { color: "#000000", offsetX: 4, offsetY: 4, blur: 4, opacity: 0.8 };
}

/**
 * 渲染请求体：去掉只读派生的超框报告 fit（后端不接收它）。文字框与对齐原样发给后端，
 * 层位置由后端放置得出（前端不算对齐）。
 */
export function toRenderAttrs(attrs: TextParams): TextParams {
  const wire: TextParams = { ...attrs };
  delete wire.fit;
  return wire;
}

/** 文字框在画布上平移 (dx, dy)（拖动文字层时同步，框随层走）。框缺省（null/undefined）原样返回。 */
export function shiftTextBox(box: TextParams["box"], dx: number, dy: number): TextParams["box"] {
  if (!box) return box;
  return { ...box, x: box.x + dx, y: box.y + dy };
}

/**
 * 整层平移 (dx, dy) 时要随之改的文字属性（唯一规则，拖动与方向键共用）：文字层的文本框跟着走；
 * 非文字层 / 无文字属性 = 空补丁。调用方把它展开进 updateLayer 的补丁里。
 */
export function textLayerShiftPatch(layer: EditorLayer | undefined, dx: number, dy: number): { text?: TextParams } {
  if (!layer || layer.kind !== "text" || !layer.text) return {};
  return { text: { ...layer.text, box: shiftTextBox(layer.text.box, dx, dy) } };
}
