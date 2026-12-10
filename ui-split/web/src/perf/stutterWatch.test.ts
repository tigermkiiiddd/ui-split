import { describe, expect, it } from "vitest";
import {
  createStutterWatch,
  stutterCauseOf,
  STUTTER_WINDOW_MS,
  type StutterFrame,
  type StutterReport,
} from "./stutterWatch";

const frame = (ms: number, over: Partial<StutterFrame> = {}): StutterFrame => ({
  ms,
  blockingMs: 0,
  styleLayoutMs: 0,
  scripts: [],
  ...over,
});

const script = (ms: number, forcedLayoutMs = 0, invoker = "MessagePort.onmessage") => ({
  invoker,
  fn: "",
  src: "index.js",
  ms,
  forcedLayoutMs,
});

function harness() {
  const reports: StutterReport[] = [];
  const timers: Array<{ fn: () => void; ms: number }> = [];
  let t = 0;
  const watch = createStutterWatch({
    report: (_message, data) => reports.push(data),
    getContext: () => ({ nodes: 7 }),
    now: () => t,
    schedule: (fn, ms) => timers.push({ fn, ms }),
  });
  return { watch, reports, timers, advance: (ms: number) => (t += ms) };
}

describe("stutterCauseOf", () => {
  it("脚本占过半 → script", () => {
    expect(stutterCauseOf(frame(200, { scripts: [script(150)] }))).toBe("script");
  });
  it("帧尾排版 + 脚本内强制排版占过半 → layout", () => {
    expect(stutterCauseOf(frame(200, { styleLayoutMs: 40, scripts: [script(100, 90)] }))).toBe("layout");
  });
  it("主线程基本空闲 → render（绘制/合成侧）", () => {
    expect(stutterCauseOf(frame(300, { styleLayoutMs: 5, scripts: [script(10)] }))).toBe("render");
  });
});

describe("createStutterWatch", () => {
  it("窗口内多帧聚合成一次上报，带最坏一帧与界面上下文", () => {
    const h = harness();
    h.watch.push(frame(80));
    h.watch.push(frame(260, { scripts: [script(20), script(200), script(5), script(1)] }));
    h.watch.push(frame(90));
    expect(h.timers).toHaveLength(1);
    expect(h.timers[0].ms).toBe(STUTTER_WINDOW_MS);
    h.timers[0].fn();
    expect(h.reports).toHaveLength(1);
    expect(h.reports[0]).toMatchObject({ frames: 3, totalMs: 430, worstMs: 260, cause: "script", env: { nodes: 7 } });
    expect(h.reports[0].worst.scripts.map((s) => s.ms)).toEqual([200, 20, 5]);
  });

  it("零星短长帧不报", () => {
    const h = harness();
    h.watch.push(frame(60));
    h.watch.push(frame(70));
    h.timers[0].fn();
    expect(h.reports).toHaveLength(0);
  });

  it("单帧不到阈值但窗口累计够长也报（持续掉帧）", () => {
    const h = harness();
    for (let i = 0; i < 6; i += 1) h.watch.push(frame(80));
    h.timers[0].fn();
    expect(h.reports).toHaveLength(1);
    expect(h.reports[0].frames).toBe(6);
  });

  it("结算后重新开窗；每小时上报有上限", () => {
    const h = harness();
    for (let i = 0; i < 130; i += 1) {
      h.watch.push(frame(500));
      h.timers[h.timers.length - 1].fn();
    }
    expect(h.timers).toHaveLength(130);
    expect(h.reports).toHaveLength(120);
    h.advance(3_600_001);
    h.watch.push(frame(500));
    h.timers[h.timers.length - 1].fn();
    expect(h.reports).toHaveLength(121);
  });
});
