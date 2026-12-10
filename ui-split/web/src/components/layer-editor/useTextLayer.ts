import { useCallback, useMemo, useState } from "react";
import { api } from "../../api";
import { fmt, msg } from "../../i18n/messages";
import { loadFonts, fontsList } from "../../image/fonts";
import type { EditorLayer, LayerDoc, TextFit, TextParams } from "../../image/layerDoc";
import { solidPaint, toRenderAttrs } from "../../image/textEffects";

/** 文字工具的落点参数（选项栏与属性面板共用同一份；效果字段 null/缺省 = 关）。 */
export type TextToolOptions = Pick<
  TextParams,
  "font" | "fontSize" | "fill" | "stroke" | "glow" | "shadow" | "bold" | "italic" | "hAlign" | "vAlign"
> & { fontSize: number; hAlign: "left" | "center" | "right"; vAlign: "top" | "middle" | "bottom" };

export const DEFAULT_TEXT_OPTIONS: TextToolOptions = {
  fontSize: 48,
  fill: solidPaint("#ffffff"),
  stroke: null,
  glow: null,
  shadow: null,
  bold: false,
  italic: false,
  hAlign: "left",
  vAlign: "top",
};

/** 后端渲染 + 放置的结果：位图地址、层原点（后端按文字框与对齐算出）、超框报告。 */
interface TextRenderResult {
  variantId: string;
  url: string;
  width: number;
  height: number;
  layerX: number;
  layerY: number;
  fit: TextFit | null;
}

/**
 * 文字图层（H 包）前端面：选项栏参数状态 + 画布点击落层 + 属性面板改参重渲染。
 * **位图只有后端一处渲染**（/api/editor/text-render）：落层与改参都是「后端渲染 → 换层 url + 缓冲」，
 * 前端不做任何文字绘制——agent 对比与人看到的是同一张。
 */
export function useTextLayer(keys: {
  /** 界面 id：文字渲染任务的寻址身份；缺省 = 未选定界面，落层拒绝并提示。 */
  screenId: string | undefined;
  doc: LayerDoc;
  loop: {
    docNow: () => LayerDoc;
    buffers: ReadonlyMap<string, HTMLCanvasElement>;
    commitStructural: (args: { doc: LayerDoc; buffers?: ReadonlyMap<string, HTMLCanvasElement> }) => void;
    repaint: () => void;
  };
  loadPixelCanvas: (url: string) => Promise<HTMLCanvasElement>;
  setNotice: (msg: string | null) => void;
  /** 画布点击落层后把工具切回移动（一次点击一层，连续误建防不住但提示了）。 */
  onPlaced: () => void;
}) {
  const { screenId, loop, loadPixelCanvas, setNotice, onPlaced } = keys;
  const [options, setOptions] = useState<TextToolOptions>(DEFAULT_TEXT_OPTIONS);
  const [placing, setPlacing] = useState(false);

  void useMemo(() => {
    if (screenId) void loadFonts(screenId);
    return null;
  }, [screenId]);

  const fonts = fontsList();

  const render = useCallback(
    async (attrs: TextParams): Promise<TextRenderResult | null> => {
      if (!screenId) {
        setNotice(msg().layerEditor.textLayer.needsProject);
        return null;
      }
      const r = await api<{
        ok?: boolean;
        variantId?: string;
        width?: number;
        height?: number;
        layerX?: number;
        layerY?: number;
        fit?: TextFit;
        error?: string;
      }>("/api/editor/text-render", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ screenId, ...toRenderAttrs(attrs) }),
      });
      if (r.error || !r.variantId) throw new Error(r.error || msg().layerEditor.textLayer.renderFailed);
      return {
        variantId: r.variantId!,
        url: `/api/gen?id=${encodeURIComponent(r.variantId!)}`,
        width: r.width ?? 0,
        height: r.height ?? 0,
        layerX: r.layerX ?? 0,
        layerY: r.layerY ?? 0,
        fit: r.fit ?? null,
      };
    },
    [screenId, setNotice]
  );

  /** T 工具画布点击：在落点新建文字框（左上角 = 点击处，宽高按墨迹），内容先给占位，属性面板里改。 */
  const placeText = useCallback(
    (docX: number, docY: number) => {
      if (placing) return;
      setPlacing(true);
      void (async () => {
        try {
          const box = { x: Math.round(docX), y: Math.round(docY), w: null, h: null };
          const attrs: TextParams = { content: msg().layerEditor.defaultName.text, ...options, box, opacity: 1 };
          const r = await render(attrs);
          if (!r) return;
          const buf = await loadPixelCanvas(r.url);
          const docNow = loop.docNow();
          const id = newLayerIdLocal(docNow.layers);
          const layer: EditorLayer = {
            id,
            kind: "text",
            name: msg().layerEditor.defaultName.text,
            url: r.url,
            srcW: r.width,
            srcH: r.height,
            x: r.layerX,
            y: r.layerY,
            w: r.width,
            h: r.height,
            opacity: 1,
            visible: true,
            text: { ...attrs, fit: r.fit },
          };
          const buffers = new Map(loop.buffers);
          buffers.set(id, buf);
          loop.commitStructural({
            doc: { ...docNow, layers: [...docNow.layers, layer], selectedId: id },
            buffers,
          });
          loop.repaint();
          onPlaced();
        } catch (err: unknown) {
          setNotice(fmt(msg().layerEditor.textLayer.createFailed, { detail: String((err as { message?: unknown })?.message ?? err) }));
        } finally {
          setPlacing(false);
        }
      })();
    },
    [placing, options, render, loop, loadPixelCanvas, onPlaced, setNotice]
  );

  /**
   * 文字属性改参（属性面板 / 文本框手柄共用的唯一写入口）：合并属性 → 后端重渲染并放置（层 x/y 由后端按框与对齐给出）
   * → 原地换位图（doc + 缓冲一条撤销）。resolve = 是否真的写入（失败已在这里报 notice）。
   */
  const patchText = useCallback(
    (layerId: string, patch: Partial<TextParams>): Promise<boolean> => {
      const cur = loop.docNow().layers.find((l) => l.id === layerId);
      if (!cur || cur.kind !== "text" || !cur.text) return Promise.resolve(false);
      const merged: TextParams = { ...cur.text, ...patch };
      return (async () => {
        try {
          const r = await render(merged);
          if (!r) return false;
          const buf = await loadPixelCanvas(r.url);
          const docNow = loop.docNow();
          const layers = docNow.layers.map((l) =>
            l.id === layerId
              ? {
                  ...l,
                  x: r.layerX,
                  y: r.layerY,
                  url: r.url,
                  srcW: r.width,
                  srcH: r.height,
                  w: r.width,
                  h: r.height,
                  text: { ...merged, fit: r.fit },
                }
              : l
          );
          const buffers = new Map(loop.buffers);
          buffers.set(layerId, buf);
          loop.commitStructural({ doc: { ...docNow, layers }, buffers });
          loop.repaint();
          return true;
        } catch (err: unknown) {
          setNotice(fmt(msg().layerEditor.textLayer.rerenderFailed, { detail: String((err as { message?: unknown })?.message ?? err) }));
          return false;
        }
      })();
    },
    [render, loop, loadPixelCanvas, setNotice]
  );

  return { options, setOptions, fonts, placeText, patchText, placing };
}

function newLayerIdLocal(existing: readonly EditorLayer[]): string {
  const used = new Set(existing.map((l) => l.id));
  for (let i = 1; i < 10000; i += 1) {
    const id = `L${i}`;
    if (!used.has(id)) return id;
  }
  return `L${Date.now()}`;
}
