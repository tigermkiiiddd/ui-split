// @vitest-environment happy-dom
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { act, createElement } from "react";
import { createRoot, type Root } from "react-dom/client";
import { LAYER_EDITOR } from "../../config/settings";
import {
  CANVAS_PRESETS,
  CANVAS_SIZE_MULTIPLE,
  CanvasPresetPicker,
  isValidCanvasSide,
  nearestCanvasSide,
  sizeForTier,
  tierOptionsFor,
} from "./CanvasPresetPicker";

/**
 * 初始画布尺寸选择器（2026-11-29 用户定稿）：
 * 1. 比例卡——只切比例（点卡=选中高亮，**不调 onPick**）；
 * 2. 分辨率档位下拉（720p/1080p/2K/4K，按短边定，长边随比例算，两边取 16 倍数）；
 *    切比例保留档位、切档位保留比例，W×H 由两者重算；
 * 3. 手动输入宽×高——手动一改，下拉变「自定义」；
 * 4. 「用这个尺寸」——校验通过才调 onPick（唯一入口）。
 */

const R = (id: string) => CANVAS_PRESETS.find((p) => p.id === id)!.ratio;

let root: Root | null = null;
let host: HTMLDivElement;

function mount(onPick = vi.fn()) {
  act(() => {
    root = createRoot(host);
    root.render(createElement(CanvasPresetPicker, { onPick }));
  });
  return onPick;
}

function cardOf(ratio: string): HTMLElement | undefined {
  return Array.from(document.body.querySelectorAll<HTMLElement>(".le-cp-card")).find(
    (el) => el.querySelector(".le-cp-ratio")?.textContent === ratio
  );
}

function clickCard(ratio: string) {
  const card = cardOf(ratio);
  expect(card, `比例 ${ratio} 的卡`).toBeDefined();
  act(() => card!.click());
}

function selectTier(value: string) {
  const select = document.body.querySelector<HTMLSelectElement>(".le-cp-select")!;
  act(() => {
    select.value = value;
    select.dispatchEvent(new Event("change", { bubbles: true }));
  });
}

function inputValues(): [string, string] {
  const inputs = Array.from(document.body.querySelectorAll<HTMLInputElement>(".le-cp-custom input"));
  return [inputs[0].value, inputs[1].value];
}

function setInputs(w: string, h: string) {
  const inputs = Array.from(document.body.querySelectorAll<HTMLInputElement>(".le-cp-custom input"));
  act(() => {
    const setter = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value")!.set!;
    setter.call(inputs[0], w);
    inputs[0].dispatchEvent(new Event("input", { bubbles: true }));
    setter.call(inputs[1], h);
    inputs[1].dispatchEvent(new Event("input", { bubbles: true }));
  });
}

function clickApply() {
  act(() => {
    Array.from(document.body.querySelectorAll<HTMLButtonElement>(".le-cp-custom button"))[0].click();
  });
}

describe("CanvasPresetPicker", () => {
  beforeEach(() => {
    vi.stubGlobal("IS_REACT_ACT_ENVIRONMENT", true);
    window.localStorage.clear();
    host = document.createElement("div");
    document.body.appendChild(host);
  });

  afterEach(() => {
    act(() => root?.unmount());
    root = null;
    host.remove();
    vi.unstubAllGlobals();
  });

  it("比例与档位解耦：比例卡不再带 sizes 清单，分辨率档位来自 settings（720p/1080p/2K/4K）", () => {
    for (const p of CANVAS_PRESETS) {
      expect("sizes" in p, p.id).toBe(false);
    }
    expect(CANVAS_PRESETS.length).toBeGreaterThanOrEqual(7);
    expect(LAYER_EDITOR.canvasPicker.resolutionTiers.map((t) => t.id)).toEqual(["720p", "1080p", "2K", "4K"]);
    expect(LAYER_EDITOR.canvasPicker.defaultTierId).toBe("1080p");
  });

  it("任一比例 × 任一档位的结果宽高都是 16 的整数倍，且在允许范围内", () => {
    expect(CANVAS_SIZE_MULTIPLE).toBe(16);
    for (const p of CANVAS_PRESETS) {
      for (const t of tierOptionsFor(p.ratio)) {
        expect(t.w % CANVAS_SIZE_MULTIPLE, `${p.id} ${t.id} 的宽`).toBe(0);
        expect(t.h % CANVAS_SIZE_MULTIPLE, `${p.id} ${t.id} 的高`).toBe(0);
        expect(isValidCanvasSide(t.w), `${p.id} ${t.id} 宽在范围内`).toBe(true);
        expect(isValidCanvasSide(t.h), `${p.id} ${t.id} 高在范围内`).toBe(true);
      }
    }
  });

  it("sizeForTier：9:16 + 1080p → 1088×1920（短边 1080 取 16 倍数 1088，长边 1920）", () => {
    expect(sizeForTier(R("portraitPhone"), 1080)).toEqual({ w: 1088, h: 1920 });
  });

  it("sizeForTier：16:9 + 720p → 1280×720", () => {
    expect(sizeForTier(R("landscapePhone"), 720)).toEqual({ w: 1280, h: 720 });
  });

  it("sizeForTier：横竖朝向由比例决定，同一档位 9:16 与 16:9 互换宽高", () => {
    expect(sizeForTier(R("portraitPhone"), 2160)).toEqual({ w: 2160, h: 3840 });
    expect(sizeForTier(R("landscapePhone"), 2160)).toEqual({ w: 3840, h: 2160 });
    expect(sizeForTier(R("square"), 1080)).toEqual({ w: 1088, h: 1088 });
  });

  it("tierOptionsFor：超过上限的档位 fits=false（如 maxSide=1920 时 4K 的 9:16 结果 2160×3840 被标记禁用）", () => {
    const opts = tierOptionsFor(R("portraitPhone"), 1920);
    expect(opts.find((o) => o.id === "1080p")!.fits).toBe(true);
    expect(opts.find((o) => o.id === "4K")!.fits).toBe(false);
  });

  it("每个比例卡渲染一个按真实宽高比缩放的矩形示意图", () => {
    mount();
    const shapes = Array.from(document.body.querySelectorAll<HTMLElement>(".le-cp-shape"));
    expect(shapes.length).toBe(CANVAS_PRESETS.length);
    CANVAS_PRESETS.forEach((p, i) => {
      const el = shapes[i];
      const w = parseFloat(el.style.width);
      const h = parseFloat(el.style.height);
      expect(Math.abs(w / h - p.ratio.w / p.ratio.h), `${p.id} 的示意图比例`).toBeLessThan(0.08);
    });
  });

  it("点比例卡 → 只高亮（.on），不调 onPick；默认 1080p 算出 9:16 的 W×H", () => {
    const onPick = mount();
    clickCard("9:16");
    expect(cardOf("9:16")!.classList.contains("on")).toBe(true);
    expect(cardOf("16:9")!.classList.contains("on")).toBe(false);
    expect(onPick).not.toHaveBeenCalled();
    expect(inputValues()).toEqual(["1088", "1920"]);
  });

  it("点「用这个尺寸」→ onPick 收到当前输入的宽高（唯一进入画布的入口）", () => {
    const onPick = mount();
    clickCard("9:16");
    expect(onPick).not.toHaveBeenCalled();
    clickApply();
    expect(onPick).toHaveBeenCalledWith(1088, 1920);
  });

  it("未选比例时档位下拉禁用（占位「先选比例」）；选比例后可用", () => {
    mount();
    const select = document.body.querySelector<HTMLSelectElement>(".le-cp-select")!;
    expect(select.disabled).toBe(true);
    clickCard("16:9");
    expect(document.body.querySelector<HTMLSelectElement>(".le-cp-select")!.disabled).toBe(false);
  });

  it("选 720p 档位 → 按当前比例重算 W×H，不进画布", () => {
    const onPick = mount();
    clickCard("16:9");
    selectTier("720p");
    expect(inputValues()).toEqual(["1280", "720"]);
    expect(onPick).not.toHaveBeenCalled();
  });

  it("切比例保留档位：选 720p 后切到 9:16 → 720×1280，下拉仍是 720p", () => {
    mount();
    clickCard("16:9");
    selectTier("720p");
    clickCard("9:16");
    expect(inputValues()).toEqual(["720", "1280"]);
    expect(document.body.querySelector<HTMLSelectElement>(".le-cp-select")!.value).toBe("720p");
  });

  it("切档位保留比例：选 9:16 后切到 4K → 2160×3840，比例卡仍高亮 9:16", () => {
    mount();
    clickCard("9:16");
    selectTier("4K");
    expect(inputValues()).toEqual(["2160", "3840"]);
    expect(cardOf("9:16")!.classList.contains("on")).toBe(true);
  });

  it("手动改输入 → 下拉变「自定义」", () => {
    mount();
    clickCard("9:16");
    setInputs("1200", "1600");
    expect(document.body.querySelector<HTMLSelectElement>(".le-cp-select")!.value).toBe("custom");
  });

  it("自定义输入不是 16 倍数 → 点「用这个尺寸」拒绝 + 报错，不调 onPick", () => {
    const onPick = mount();
    setInputs("1000", "1000");
    clickApply();
    expect(onPick).not.toHaveBeenCalled();
    expect(document.body.querySelector(".le-cp-error")).not.toBeNull();
  });

  it("自定义输入合法（16 倍数）→ 点「用这个尺寸」onPick 收到该宽高", () => {
    const onPick = mount();
    setInputs("1200", "1600");
    clickApply();
    expect(onPick).toHaveBeenCalledWith(1200, 1600);
  });

  it("未选比例时手动输入仍可用", () => {
    const onPick = mount();
    setInputs("1200", "1600");
    clickApply();
    expect(onPick).toHaveBeenCalledWith(1200, 1600);
  });

  it("UI 上标注「16 的倍数」约束", () => {
    mount();
    expect(document.body.querySelector(".le-cp-note")?.textContent ?? "").toContain("16");
  });

  it("nearestCanvasSide：非倍数取就近合法值，并夹进界面上下限", () => {
    expect(nearestCanvasSide(1000)).toBe(1000 - (1000 % 16) + (1000 % 16 >= 8 ? 16 : 0));
    expect(nearestCanvasSide(0)).toBeGreaterThanOrEqual(LAYER_EDITOR.minCanvasSidePx);
    expect(nearestCanvasSide(999999)).toBe(LAYER_EDITOR.maxCanvasSidePx);
    expect(nearestCanvasSide(1024) % 16).toBe(0);
  });
});
