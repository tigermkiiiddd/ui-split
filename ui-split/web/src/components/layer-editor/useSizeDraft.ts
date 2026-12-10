import { useCallback, useState } from "react";
import { fmt, msg } from "../../i18n/messages";
import { draftToPx, lockedOtherPx, pxToDraft, type SizeUnit } from "../../image/imageSize";

/**
 * 尺寸对话框的共用草稿状态（画布大小 / 图像大小共用）：
 * 单位（像素 / 百分比）、宽高草稿文本、约束比例开关，以及确定时可用的像素结果。
 *
 * 草稿始终是字符串，只在 `px` 上确定时解析（见 imageSize.draftToPx），中间态不被改写。
 * 切换单位时把当前草稿换算过去；草稿不合法时以当前画布尺寸为准，不写出 NaN。
 */
export interface SizeDraft {
  unit: SizeUnit;
  setUnit: (next: SizeUnit) => void;
  wText: string;
  hText: string;
  setWText: (text: string) => void;
  setHText: (text: string) => void;
  lock: boolean;
  setLock: (on: boolean) => void;
  /** 两边都合法时的像素结果；否则 null。 */
  px: { w: number; h: number } | null;
  /** 不合法时的提示文案；合法 = null。 */
  error: string | null;
}

export function useSizeDraft(
  cur: { w: number; h: number },
  opts: { min: number; max: number; lock: boolean }
): SizeDraft {
  const { min, max } = opts;
  const [unit, setUnitState] = useState<SizeUnit>("px");
  const [wText, setWTextState] = useState(String(cur.w));
  const [hText, setHTextState] = useState(String(cur.h));
  const [lock, setLock] = useState(opts.lock);

  const setUnit = useCallback(
    (next: SizeUnit) => {
      if (next === unit) return;
      const w = draftToPx(wText, unit, cur.w, min, max) ?? cur.w;
      const h = draftToPx(hText, unit, cur.h, min, max) ?? cur.h;
      setUnitState(next);
      setWTextState(pxToDraft(w, next, cur.w));
      setHTextState(pxToDraft(h, next, cur.h));
    },
    [unit, wText, hText, cur.w, cur.h, min, max]
  );

  /** 约束比例：百分比模式下两边百分比相同；像素模式下另一边按原宽高比算。 */
  const setWText = useCallback(
    (text: string) => {
      setWTextState(text);
      if (!lock) return;
      if (unit === "percent") {
        setHTextState(text);
        return;
      }
      const px = draftToPx(text, "px", cur.w, min, max);
      if (px !== null) setHTextState(String(lockedOtherPx("w", px, cur)));
    },
    [lock, unit, cur, min, max]
  );

  const setHText = useCallback(
    (text: string) => {
      setHTextState(text);
      if (!lock) return;
      if (unit === "percent") {
        setWTextState(text);
        return;
      }
      const px = draftToPx(text, "px", cur.h, min, max);
      if (px !== null) setWTextState(String(lockedOtherPx("h", px, cur)));
    },
    [lock, unit, cur, min, max]
  );

  const wPx = draftToPx(wText, unit, cur.w, min, max);
  const hPx = draftToPx(hText, unit, cur.h, min, max);
  const px = wPx !== null && hPx !== null ? { w: wPx, h: hPx } : null;

  return {
    unit,
    setUnit,
    wText,
    hText,
    setWText,
    setHText,
    lock,
    setLock,
    px,
    error: px ? null : fmt(msg().layerEditor.sizeDraft.rangeError, { min, max }),
  };
}
