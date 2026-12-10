import { useMessages } from "../../../../i18n/useMessages";
import { cropBackgroundStyle, variantImageUrl, type Bbox } from "./uiSplitViewModel";

/**
 * 按 bbox 从整图里裁一块显示（CSS background，不新增后端接口）。
 * image 是这张整图的像素宽高（输入/工作底图/移除底图都是整帧同尺寸）。variantId 为 null = 无图可裁，显示空槽。
 */
export function BboxCrop({
  variantId,
  bbox,
  image,
  sizePx,
}: {
  variantId: string | null;
  bbox: Bbox;
  image: { width: number; height: number };
  sizePx: number;
}) {
  const m = useMessages();
  if (variantId == null) return <EmptySlot sizePx={sizePx} />;
  const style = cropBackgroundStyle(bbox, image, sizePx);
  return (
    <div
      role="img"
      aria-label={m.layerEditorPanels.uiSplit.thumbs.cropLabel}
      style={{
        width: sizePx,
        height: sizePx,
        backgroundImage: `url("${variantImageUrl(variantId)}")`,
        ...style,
      }}
    />
  );
}

/** 抠图结果（棋盘格底，整张 contain）；alpha=true 时为透明通道视图（黑底白剪影）。 */
export function CutoutImage({
  variantId,
  fetchPx,
  alpha = false,
}: {
  variantId: string;
  fetchPx: number;
  alpha?: boolean;
}) {
  return (
    <img
      className={alpha ? "ui-split-alpha-img" : "ui-split-cutout-img"}
      src={variantImageUrl(variantId, fetchPx)}
      alt=""
      draggable={false}
    />
  );
}

/** 还没有这张图的空槽：虚线框，图形表达「没抠过 / 没有」。 */
export function EmptySlot({ sizePx, tone }: { sizePx: number; tone?: "bad" }) {
  return (
    <span
      className="ui-split-empty-slot"
      data-tone={tone}
      style={{ width: sizePx, height: sizePx }}
      aria-hidden="true"
    />
  );
}
