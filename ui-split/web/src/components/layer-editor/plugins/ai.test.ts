// @vitest-environment happy-dom
import { afterEach, describe, expect, it } from "vitest";
import { useAiPlugin } from "./ai";
import { aiKeys, mountPlugin, type AiKeys, type MountedPlugin } from "./pluginTestKit";

let mounted: MountedPlugin<AiKeys> | null = null;
function mount(over: Partial<AiKeys> = {}) {
  const keys = aiKeys(over);
  mounted = mountPlugin(useAiPlugin, keys);
  return { p: mounted, keys };
}
afterEach(() => {
  mounted?.unmount();
  mounted = null;
});

describe("AI 插件", () => {
  it("命令 id、不进顶栏菜单、无快捷键", () => {
    const { p } = mount();
    expect(p.commands().map((c) => [c.id, c.menu, c.shortcut])).toEqual([
      ["ai.removeSplit", undefined, undefined],
      ["ai.inpaint", undefined, undefined],
    ]);
  });

  it("选中层有蒙版才可用", () => {
    const { p } = mount({ hasMaskOnSelected: false });
    expect(p.command("ai.removeSplit").enabled).toBe(false);
    expect(p.command("ai.inpaint").enabled).toBe(false);
    p.update(aiKeys({ hasMaskOnSelected: true }));
    expect(p.command("ai.removeSplit").enabled).toBe(true);
    expect(p.command("ai.inpaint").enabled).toBe(true);
  });

  it("run 打开对应弹窗", () => {
    const { p, keys } = mount();
    p.command("ai.removeSplit").run();
    p.command("ai.inpaint").run();
    expect(keys.openRemoveSplit).toHaveBeenCalledTimes(1);
    expect(keys.openInpaint).toHaveBeenCalledTimes(1);
  });
});
