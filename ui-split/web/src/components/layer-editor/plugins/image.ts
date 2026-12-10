import { fmt, msg } from "../../../i18n/messages";
import { CANVAS_BG_PRESETS } from "../../../image/layerDoc";
import type { CommandDef, PluginContribution } from "../shell/contract";

/** 「图像」插件：图像大小 / 画布大小 / 收紧到内容 / AI 扩图 / 底色。 */
export function useImagePlugin(keys: {
  /** 当前画布底色；null = 透明 */
  canvasBg: string | null;
  openImageSize: () => void;
  openCanvasSize: () => void;
  tightenCanvas: () => void;
  /** AI 扩图：把画布里的透明区域用 AI 补上内容（与「画布大小」的几何扩容是两件事）。 */
  openAiOutpaint: () => void;
  setCanvasBg: (bg: string | null) => void;
  /** 弹出系统取色器（容器里一个隐藏的 <input type="color">） */
  pickCustomBg: () => void;
}): PluginContribution {
  const { canvasBg, openImageSize, openCanvasSize, tightenCanvas, openAiOutpaint, setCanvasBg, pickCustomBg } = keys;
  const t = msg().layerEditor.plugins.image;
  const bgSlot = (order: number) => ({ id: "image" as const, group: 2, order, submenu: t.bgSub });
  const bgCommands: CommandDef[] = [
    {
      id: "image.bg.transparent",
      title: t.transparent,
      hint: t.transparentHint,
      menu: bgSlot(1),
      checked: canvasBg === null,
      run: () => setCanvasBg(null),
    },
    ...CANVAS_BG_PRESETS.map(
      (color, i): CommandDef => ({
        id: `image.bg.${color}`,
        title: color,
        hint: fmt(t.bgHint, { color }),
        swatch: color,
        menu: bgSlot(2 + i),
        checked: canvasBg === color,
        run: () => setCanvasBg(color),
      })
    ),
    {
      id: "image.bg.custom",
      title: t.custom,
      hint: t.customHint,
      menu: bgSlot(2 + CANVAS_BG_PRESETS.length),
      run: pickCustomBg,
    },
  ];
  return {
    commands: [
      {
        id: "image.imageSize",
        title: t.imageSize,
        hint: t.imageSizeHint,
        menu: { id: "image", group: 1, order: 1 },
        run: openImageSize,
      },
      {
        id: "image.canvasSize",
        title: t.canvasSize,
        hint: t.canvasSizeHint,
        menu: { id: "image", group: 1, order: 2 },
        run: openCanvasSize,
      },
      {
        id: "image.tighten",
        title: t.tighten,
        hint: t.tightenHint,
        menu: { id: "image", group: 1, order: 3 },
        run: tightenCanvas,
      },
      {
        id: "image.aiOutpaint",
        title: t.aiOutpaint,
        hint: t.aiOutpaintHint,
        menu: { id: "image", group: 1, order: 4 },
        run: openAiOutpaint,
      },
      ...bgCommands,
    ],
  };
}
