import { useEffect, useRef } from "react";
import { LAYER_EDITOR } from "../../../config/settings";
import { useMessages } from "../../../i18n/useMessages";

/**
 * 图层行的缩略图。都从**像素缓冲**画（不是图片 URL）：编辑过的层 URL 已过期，用图会显示旧内容，
 * 出现"改了但缩略图没变"的假象。刷新**防抖 250ms**——铅笔逐段落墨每次都触发 pixelVersion，
 * 缩略图跟着整幅重采样会把大图拖死（实测定位 P6）；收笔后 250ms 刷一次足够"看着对"。
 */

/** 把缓冲等比缩进 size×size 的画布（按设备像素比放大保清晰）；underlay 非空时先铺底色。 */
function drawFitted(canvas: HTMLCanvasElement, source: HTMLCanvasElement | undefined, underlay: string | null) {
  const size = LAYER_EDITOR.layerRowThumbPx;
  const dpr = Math.min(2, window.devicePixelRatio || 1);
  canvas.width = Math.round(size * dpr);
  canvas.height = Math.round(size * dpr);
  const ctx = canvas.getContext("2d");
  if (!ctx) return;
  ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
  ctx.clearRect(0, 0, size, size);
  if (underlay) {
    ctx.fillStyle = underlay;
    ctx.fillRect(0, 0, size, size);
  }
  if (!source || !source.width || !source.height) return;
  const scale = Math.min(size / source.width, size / source.height);
  const w = source.width * scale;
  const h = source.height * scale;
  ctx.imageSmoothingEnabled = true;
  ctx.drawImage(source, (size - w) / 2, (size - h) / 2, w, h);
}

function useDebouncedThumb(source: HTMLCanvasElement | undefined, pixelVersion: number, underlay: string | null) {
  const ref = useRef<HTMLCanvasElement>(null);
  useEffect(() => {
    const timer = window.setTimeout(() => {
      if (ref.current) drawFitted(ref.current, source, underlay);
    }, 250);
    return () => window.clearTimeout(timer);
  }, [source, pixelVersion, underlay]);
  return ref;
}

/** 位图缩略图。 */
export function LayerThumb({
  buffer,
  pixelVersion,
  alt,
}: {
  buffer: HTMLCanvasElement | undefined;
  pixelVersion: number;
  alt: string;
}) {
  const ref = useDebouncedThumb(buffer, pixelVersion, null);
  return (
    <div className="le-thumb" title={alt}>
      {buffer ? (
        <canvas ref={ref} width={LAYER_EDITOR.layerRowThumbPx} height={LAYER_EDITOR.layerRowThumbPx} />
      ) : (
        <span className="le-thumb-wait">…</span>
      )}
    </div>
  );
}

/** 蒙版缩略图：底色填黑——透出黑代表遮蔽，画白代表显露，PS 同款黑白缩略图。 */
export function MaskThumb({
  maskBuffer,
  pixelVersion,
}: {
  maskBuffer: HTMLCanvasElement | undefined;
  pixelVersion: number;
}) {
  const m = useMessages();
  const ref = useDebouncedThumb(maskBuffer, pixelVersion, "#000000");
  return (
    <div className="le-thumb le-thumb-mask" title={m.layerEditorPanels.layerThumbs.maskThumb}>
      {maskBuffer ? (
        <canvas ref={ref} width={LAYER_EDITOR.layerRowThumbPx} height={LAYER_EDITOR.layerRowThumbPx} />
      ) : (
        <span className="le-thumb-wait">…</span>
      )}
    </div>
  );
}
