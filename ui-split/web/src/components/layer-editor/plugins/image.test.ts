// @vitest-environment happy-dom
import { afterEach, describe, expect, it } from "vitest";
import { CANVAS_BG_PRESETS } from "../../../image/layerDoc";
import { useImagePlugin } from "./image";
import { imageKeys, mountPlugin, type ImageKeys, type MountedPlugin } from "./pluginTestKit";

let mounted: MountedPlugin<ImageKeys> | null = null;
function mount(over: Partial<ImageKeys> = {}) {
  const keys = imageKeys(over);
  mounted = mountPlugin(useImagePlugin, keys);
  return { p: mounted, keys };
}
afterEach(() => {
  mounted?.unmount();
  mounted = null;
});

describe("图像插件", () => {
  it("命令 id 集合：三条尺寸命令 + 透明 + 各预设色 + 自定义", () => {
    const { p } = mount();
    expect(p.commands().map((c) => c.id)).toEqual([
      "image.imageSize",
      "image.canvasSize",
      "image.tighten",
      "image.aiOutpaint",
      "image.bg.transparent",
      ...CANVAS_BG_PRESETS.map((c) => `image.bg.${c}`),
      "image.bg.custom",
    ]);
    expect(p.commands().every((c) => c.menu?.id === "image")).toBe(true);
  });

  it("菜单位置：组1 四条尺寸命令；组2「底色」子菜单", () => {
    const { p } = mount();
    expect(p.commands().slice(0, 4).map((c) => [c.title, c.menu?.group, c.menu?.order, c.menu?.submenu])).toEqual([
      ["图像大小…", 1, 1, undefined],
      ["画布大小…", 1, 2, undefined],
      ["收紧到内容", 1, 3, undefined],
      ["AI 扩图…", 1, 4, undefined],
    ]);
    const bg = p.commands().slice(4);
    expect(bg.every((c) => c.menu?.group === 2 && c.menu.submenu === "底色")).toBe(true);
    const orders = bg.map((c) => c.menu?.order ?? 0);
    expect(orders).toEqual([...orders].sort((a, b) => a - b));
    expect(new Set(orders).size).toBe(orders.length);
  });

  it("尺寸命令与收紧调用对应函数", () => {
    const { p, keys } = mount();
    p.command("image.imageSize").run();
    p.command("image.canvasSize").run();
    p.command("image.tighten").run();
    p.command("image.aiOutpaint").run();
    expect(keys.openImageSize).toHaveBeenCalledTimes(1);
    expect(keys.openCanvasSize).toHaveBeenCalledTimes(1);
    expect(keys.tightenCanvas).toHaveBeenCalledTimes(1);
    // AI 扩图与「画布大小」（几何扩容）是两条独立命令，别接错。
    expect(keys.openAiOutpaint).toHaveBeenCalledTimes(1);
  });

  it("预设色：swatch 为该色，title 用色值", () => {
    const { p } = mount();
    for (const color of CANVAS_BG_PRESETS) {
      const cmd = p.command(`image.bg.${color}`);
      expect(cmd.swatch).toBe(color);
      expect(cmd.title).toBe(color);
    }
  });

  it("checked 表示当前底色：透明时只有「透明」勾选", () => {
    const { p } = mount({ canvasBg: null });
    const checked = p.commands().filter((c) => c.checked === true).map((c) => c.id);
    expect(checked).toEqual(["image.bg.transparent"]);
  });

  it("checked 表示当前底色：某预设色时只有该色勾选；自定义色不勾任何项", () => {
    const color = CANVAS_BG_PRESETS[1];
    const { p } = mount({ canvasBg: color });
    expect(p.commands().filter((c) => c.checked === true).map((c) => c.id)).toEqual([`image.bg.${color}`]);
    p.update(imageKeys({ canvasBg: "#123456" }));
    expect(p.commands().filter((c) => c.checked === true)).toEqual([]);
  });

  it("透明 / 预设色 run 设置底色；自定义…只弹出取色器", () => {
    const { p, keys } = mount();
    p.command("image.bg.transparent").run();
    p.command(`image.bg.${CANVAS_BG_PRESETS[0]}`).run();
    expect(keys.setCanvasBg).toHaveBeenNthCalledWith(1, null);
    expect(keys.setCanvasBg).toHaveBeenNthCalledWith(2, CANVAS_BG_PRESETS[0]);
    p.command("image.bg.custom").run();
    expect(keys.pickCustomBg).toHaveBeenCalledTimes(1);
    expect(keys.setCanvasBg).toHaveBeenCalledTimes(2);
  });
});
