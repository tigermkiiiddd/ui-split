/**
 * 卡顿看门狗（取证用）：把用户真实使用中的长帧归因后经 report（→ POST /api/clientlog）落日志。
 *
 * 为什么需要：画布/会话的性能问题只在真实条件下出现（长会话流式中、本地生成占着显卡、
 * 特定画布与缩放档），空载复测复现不了。这里常驻观察浏览器的长帧记录
 * （long-animation-frame；老内核回退 longtask），按窗口聚合后落一行日志：
 * 卡了几帧、最坏一帧多长、时间花在脚本还是排版/绘制、是哪类回调引起的、当时在做什么。
 *
 * 只读观察：不挡事件、不写状态；页面不可见时的记录丢弃（后台节流的假长帧）。
 * 聚合窗口内最多报一次，另有每小时上限，卡得再厉害也不会刷爆日志。
 */

export interface StutterScript {
  /** 触发方（如 "DIV.onpointermove" / "MessagePort.onmessage" / "TimerHandler:setTimeout"）。 */
  invoker: string;
  fn: string;
  src: string;
  ms: number;
  /** 该脚本内被强制同步排版占掉的时间。 */
  forcedLayoutMs: number;
}

export interface StutterFrame {
  ms: number;
  blockingMs: number;
  /** 帧尾样式计算 + 排版耗时（不含脚本内的强制排版）。 */
  styleLayoutMs: number;
  scripts: StutterScript[];
}

export interface StutterReport {
  frames: number;
  totalMs: number;
  worstMs: number;
  /** 最坏一帧的主因：script=脚本执行、layout=样式/排版、render=主线程空闲（绘制/合成/显卡侧）。 */
  cause: "script" | "layout" | "render";
  worst: StutterFrame;
  env: Record<string, unknown>;
}

export interface StutterWatch {
  push: (frame: StutterFrame) => void;
  /** 立即结算当前窗口（测试 / 页面卸载用）。 */
  flush: () => void;
}

export interface StutterWatchOptions {
  report: (message: string, data: StutterReport) => void;
  getContext?: () => Record<string, unknown>;
  now?: () => number;
  schedule?: (fn: () => void, ms: number) => void;
}

/** 聚合窗口：首个长帧起算，窗口结束结算一次。 */
export const STUTTER_WINDOW_MS = 5000;
/** 窗口内最坏一帧不足此值、且累计不足 STUTTER_TOTAL_MS 的不报（零星 50ms 级长帧不算卡）。 */
export const STUTTER_WORST_MS = 120;
export const STUTTER_TOTAL_MS = 400;
const HOURLY_CAP = 120;
const TOP_SCRIPTS = 3;

/** 最坏一帧时间主要花在哪：脚本占过半=script；样式排版占过半=layout；都不占=主线程外（绘制/合成）。 */
export function stutterCauseOf(frame: StutterFrame): StutterReport["cause"] {
  const forced = frame.scripts.reduce((sum, s) => sum + s.forcedLayoutMs, 0);
  const script = frame.scripts.reduce((sum, s) => sum + s.ms, 0) - forced;
  const layout = frame.styleLayoutMs + forced;
  if (script >= frame.ms / 2) return "script";
  if (layout >= frame.ms / 2) return "layout";
  return script + layout >= frame.ms / 2 ? (script >= layout ? "script" : "layout") : "render";
}

export function createStutterWatch(opts: StutterWatchOptions): StutterWatch {
  const now = opts.now ?? (() => performance.now());
  const schedule = opts.schedule ?? ((fn, ms) => void globalThis.setTimeout(fn, ms));
  let frames: StutterFrame[] = [];
  let windowOpen = false;
  let hourStart = now();
  let hourCount = 0;

  const flush = () => {
    windowOpen = false;
    const batch = frames;
    frames = [];
    if (batch.length === 0) return;
    const worst = batch.reduce((a, b) => (b.ms > a.ms ? b : a));
    const totalMs = batch.reduce((sum, f) => sum + f.ms, 0);
    if (worst.ms < STUTTER_WORST_MS && totalMs < STUTTER_TOTAL_MS) return;
    const t = now();
    if (t - hourStart > 3_600_000) {
      hourStart = t;
      hourCount = 0;
    }
    if (hourCount >= HOURLY_CAP) return;
    hourCount += 1;
    const cause = stutterCauseOf(worst);
    opts.report(`界面卡顿：${batch.length} 帧 / 最坏 ${Math.round(worst.ms)}ms / ${cause}`, { // i18n-exempt: 卡顿日志文本
      frames: batch.length,
      totalMs: Math.round(totalMs),
      worstMs: Math.round(worst.ms),
      cause,
      worst: {
        ...worst,
        scripts: [...worst.scripts].sort((a, b) => b.ms - a.ms).slice(0, TOP_SCRIPTS),
      },
      env: opts.getContext?.() ?? {},
    });
  };

  return {
    push(frame) {
      frames.push(frame);
      if (windowOpen) return;
      windowOpen = true;
      schedule(flush, STUTTER_WINDOW_MS);
    },
    flush,
  };
}

/** long-animation-frame 条目里本模块用到的字段（lib.dom 尚无此类型）。 */
interface LoafEntry extends PerformanceEntry {
  blockingDuration?: number;
  styleAndLayoutStart?: number;
  scripts?: Array<{
    invoker?: string;
    sourceFunctionName?: string;
    sourceURL?: string;
    duration: number;
    forcedStyleAndLayoutDuration?: number;
  }>;
}

function frameOf(entry: LoafEntry): StutterFrame {
  const end = entry.startTime + entry.duration;
  return {
    ms: Math.round(entry.duration),
    blockingMs: Math.round(entry.blockingDuration ?? 0),
    styleLayoutMs: entry.styleAndLayoutStart ? Math.max(0, Math.round(end - entry.styleAndLayoutStart)) : 0,
    scripts: (entry.scripts ?? []).map((s) => ({
      invoker: (s.invoker ?? "").slice(0, 80),
      fn: (s.sourceFunctionName ?? "").slice(0, 60),
      // 只留文件名：源 URL 的查询串可能带 id，日志里不需要
      src: (s.sourceURL ?? "").split(/[?#]/)[0].split("/").pop() ?? "",
      ms: Math.round(s.duration),
      forcedLayoutMs: Math.round(s.forcedStyleAndLayoutDuration ?? 0),
    })),
  };
}

/** 卡顿当下界面在做什么：只在结算时读一次 DOM（每窗口至多一次），不进任何渲染路径。 */
function readUiContext(): Record<string, unknown> {
  const world = document.querySelector<HTMLElement>(".world");
  return {
    nodes: document.querySelectorAll(".node").length,
    wires: document.querySelectorAll(".wire").length,
    videos: document.querySelectorAll(".world video").length,
    zoom: Number(world?.style.getPropertyValue("--camera-zoom") || 0),
    panning: !!world?.classList.contains("gesturing"),
    draggingNode: !!document.querySelector(".node.dragging"),
    agentStreaming: !!document.querySelector(".agent-streaming"),
    chatCards: document.querySelector(".agent-chat-log")?.childElementCount ?? 0,
    viewport: `${window.innerWidth}x${window.innerHeight}`,
  };
}

/** 页面启动时装一次：常驻整页生命周期。内核不支持长帧观察则静默不装。 */
export function installStutterWatch(report: StutterWatchOptions["report"]): void {
  if (typeof PerformanceObserver === "undefined") return;
  const supported = PerformanceObserver.supportedEntryTypes ?? [];
  const type = supported.includes("long-animation-frame")
    ? "long-animation-frame"
    : supported.includes("longtask")
      ? "longtask"
      : null;
  if (!type) return;
  const watch = createStutterWatch({ report, getContext: readUiContext });
  const observer = new PerformanceObserver((list) => {
    if (document.visibilityState !== "visible") return;
    for (const entry of list.getEntries()) watch.push(frameOf(entry as LoafEntry));
  });
  observer.observe({ type, buffered: false });
}
