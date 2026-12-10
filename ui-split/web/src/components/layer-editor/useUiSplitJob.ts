import { useCallback, useEffect, useRef, useState } from "react";
import { api } from "../../api";
import type { TextParams } from "../../image/layerDoc";
import {
  fetchUiSplitJobDetail,
  fetchUiSplitJobList,
  noteUiSplitWrite,
  useUiSplitEvents,
  waitForUiSplitTask,
  type UiSplitJobListRow,
} from "./uiSplitRequests";

/** 批量抠图的一项（与后端 /api/ui-split/extractBatch 的 items 同形）。 */
export interface UiSplitBatchItem {
  elementId: string;
  prompt: string;
  removePrompt: string;
}

/** 批量抠图里一个元素的结果：ok=false 时 error 是后端给的拒绝原因。 */
export interface UiSplitBatchResultRow {
  elementId: string;
  ok: boolean;
  taskId?: string;
  warning?: string | null;
  error?: string;
}

/** 一次抠图尝试（面板展示形状；与后端 AttemptPanelOf 同口径，state 为后端派生的中文枚举）。 */
export interface UiSplitAttemptView {
  seq: number;
  op: string;
  taskId: string | null;
  /** 抠图产物变体（没有 = 还没产出或失败）。 */
  variantId: string | null;
  /** 这次尝试移除后的整帧底图变体（第四格）。 */
  removalVariantId: string | null;
  /** 这次尝试送进工作流的输入底图变体（展开第一格切到它时用；组件切片没有 = null）。 */
  sourceVariantId: string | null;
  /** 在抠 / 失败 / 已失效（改框作废）/ 已采用 / 被新尝试替换 / 未采用 / 待判断。 */
  state: string;
  /** 非空 = 元素改过框/形状，这次抠图作废，必须重抠（后端 StaleReason）。 */
  staleReason?: string | null;
  cutoutPrompt: string | null;
  removePrompt: string | null;
  /** 这次抠图用的移除链 / 抠图链外扩倍数；null = 当时用模板默认。展开表单滑条以它为初值。 */
  removeCropExpand?: number | null;
  cutoutCropExpand?: number | null;
  /** 候选落点（画布坐标）：抠图层落在这里（采用时同一计算）；还没完成/失败 = null。待审层用它叠加。 */
  placeRect: { x: number; y: number; w: number; h: number } | null;
}

/** 被抹记录：未做元素的 bbox 与已采用元素的贴回范围相交时登记。 */
export interface UiSplitErasureView {
  elementId: string;
  name: string;
  rect: { x: number; y: number; w: number; h: number };
}

/** 拆 UI 元素（面板展示形状；bbox 为原图像素）。 */
export interface UiSplitElementView {
  id: string;
  name: string;
  category: string;
  bbox: { x: number; y: number; w: number; h: number };
  shape?: string | null;
  /** 图片字的逐字原文（后端 status 带出；普通文字可无）。 */
  text?: string | null;
  z: number;
  state: "todo" | "done" | "abandoned";
  /** 后端判定：false = 普通文字，不抠图（走移除→文字图层），面板不给抠图表单。 */
  extractable: boolean;
  liveState: "todo" | "running" | "done" | "abandoned";
  accepted?: { seq: number; rect?: { x: number; y: number; w: number; h: number } } | null;
  /** 非空 = 已采用的结果是按旧框切的（元素后来改过框），必须重抠，收工会被后端拒。 */
  staleAcceptedReason?: string | null;
  abandonReason?: string | null;
  blockedBy: string[];
  attempts: UiSplitAttemptView[];
  erasedBy: UiSplitErasureView[];
  /**
   * 参照裁片的底图变体（后端单源 RefVariantOf）：有尝试 = 最近一次送进工作流的输入；没有 = 当前工作底图。
   * 行缩略图与展开第一格都用它；null = 当前底图不可得（草稿已收工/丢弃且无尝试）。
   */
  refVariantId: string | null;
  /** 智能重建的最近一条（后端 rebuild 视图）；没有 = null。running 时元素显示进度，failed 时显示后端给的原因。 */
  rebuild?: UiSplitRebuildView | null;
  /** 重抠已采用元素时的移除链（后端只读计划，按执行顺序）；空 = 普通抠图。非空时抠图必须给每个的移除提示词。 */
  rebuildChain?: UiSplitRebuildChainItem[];
}

/** 智能重建的进度（后端 rebuild 视图）。steps 按执行顺序，status 与后端 UiSplitRebuildStep 同口径。 */
export interface UiSplitRebuildView {
  id: string;
  status: "running" | "submitted" | "failed";
  error?: string | null;
  taskId?: string | null;
  steps: { elementId: string; name: string; status: "pending" | "running" | "done" | "failed" }[];
}

/** 移除链上的一项（重抠已采用元素时，它上方压着的已采用元素）。 */
export interface UiSplitRebuildChainItem {
  elementId: string;
  name: string;
  z: number;
}

/** 提交时随 extract 带上的移除提示词（与移除链一一对应；removePrompt 空 = 纯移除）。 */
export interface UiSplitRebuildRemovalDraft {
  elementId: string;
  removePrompt: string;
}

/** 重抠随 extract 带上的两条链外扩倍数（与手动拆图弹窗同字段名；能力不支持时整个不传）。 */
export interface UiSplitExtractExpand {
  removeCropExpand: number;
  cutoutCropExpand: number;
}

/** 作业级修补尝试（bbox 编辑 / 整体提取，后端 jobAttempts）。 */
export interface UiSplitJobAttemptView {
  seq: number;
  op: string;
  taskId: string | null;
  sourceVariantId: string | null;
  rect: { x: number; y: number; w: number; h: number } | null;
  adopted: boolean;
  at: string;
  note: string | null;
  lastTask: {
    taskId: string;
    status: string;
    error?: string | null;
    resultVariantIds?: string[];
  } | null;
}

/** 文字元素重建参数（POST /api/ui-split/text + 可选移除提示词）。 */
export interface UiSplitTextRebuildParams {
  content: string;
  font?: string;
  fontSize: number;
  color: string;
  /** 移除底图文字时传给 /api/ui-split/edit 的提示词（空 = 后端默认）。 */
  removePrompt?: string;
  /** 若画布上已有对应文字层，沿用它的描边/发光/投影/粗斜/对齐等样式，不覆盖清空。 */
  preserve?: Partial<TextParams> | null;
}

export interface UiSplitJobView {
  jobId: string;
  /** 作业所在的界面（作业绑定 screen 当前版本开工时的版本，见 sourceVersionKey）。 */
  screenId: string;
  /**
   * 作业状态。idle = 面板常驻但当前没有作业（EMPTY_UI_SPLIT_JOB_VIEW 用），
   * 它只让控件骨架挂住、状态图标不转圈；真作业一到就被后端状态整体替换。
   */
  status: "running" | "done" | "stopped" | "discarded" | "idle";
  /** 当前阶段（list/omission_check/align/layering/cutout/text/finish，后端 StageOf 推出）。 */
  stage: string;
  /** 已完成的阶段（后端 StageOrder 的子集）。 */
  stagesDone: string[];
  route: { start: string };
  /** 开工原图（width/height 为原图像素，行与展开的裁片按它的尺寸算切法；参照裁片的图来源见 refVariantId）。 */
  source: { variantId: string; width: number; height: number };
  backgroundVariantId: string | null;
  counts: { total: number; done: number; abandoned: number; todo: number; inFlight: number };
  elements: UiSplitElementView[];
  jobAttempts?: UiSplitJobAttemptView[];
  log: { at: string; actor: string; op: string; elementId?: string; note: string }[];
  /** 工作底图最近一次被自动从后台备份放回的时刻（UTC ISO）；null = 没发生过。面板据此显示一次性通知。 */
  workingBaseRestoredAt: string | null;
}

/**
 * 全零作业视图（常驻面板用）：**split 面板 UI 常驻**（2026-11-28 用户定稿「图2 UI 常驻」）——
 * 没有作业时浮窗仍渲染真 UiSplitPanel 的完整控件骨架（0/0、空元素表、批量/切片区）。
 * 不是状态机的新状态：任何真作业一到就整体替换它。
 *
 * status 用 "idle"（待开始）而非 "running"：没有作业时状态图标必须**不转圈**
 * （running 会点亮 loader 的 spin 动画，看起来像永远在跑——2026-11-29 用户指出「没任务的时候这个圈都一直在转」）。
 */
export const EMPTY_UI_SPLIT_JOB_VIEW: UiSplitJobView = Object.freeze({
  jobId: "",
  screenId: "",
  status: "idle",
  stage: "list",
  stagesDone: [],
  route: { start: "" },
  source: { variantId: "", width: 0, height: 0 },
  backgroundVariantId: null,
  counts: { total: 0, done: 0, abandoned: 0, todo: 0, inFlight: 0 },
  elements: [],
  log: [],
  workingBaseRestoredAt: null,
});

/**
 * 面板显示哪个作业：只显示还活着的作业——进行中优先，其次已停止（可继续）。
 * 已丢弃（草稿已被丢掉，记录里的采用都已作废）与已完成的作业不进面板；没有活着的作业 = 面板收起。
 * 后端按 screen 列作业；这里按「作业绑定的版本 = 编辑器当前版本」再筛一道（换版本后旧作业不进面板）。
 */
export function pickPanelJob(list: UiSplitJobListRow[], versionKey?: string): UiSplitJobListRow | undefined {
  const alive = list.filter((j) => j.status === "running" || j.status === "stopped");
  if (versionKey) {
    // 限定了版本就只认该版本上的活作业：换版本后旧版本的作业不进面板（不回落不猜）。
    const onVersion = alive.filter((j) => j.versionKey === versionKey);
    return onVersion.find((j) => j.status === "running") ?? onVersion[0];
  }
  return alive.find((j) => j.status === "running") ?? alive.find((j) => j.status === "stopped");
}

/**
 * 拆 UI 面板数据（失效回源，不轮询）：打开时装载，收到 `scope=uisplit` / `reset` 事件后重新拉取。
 * 事件走页面级单通道 `useServerEvents`（与 screens/任务共用一条 EventSource）；
 * 回源经 `uiSplitRequests` 合流，同一时刻同一作业只发一次请求。
 */
export function useUiSplitJob(keys: {
  /** 界面 id：作业与拆 UI 通道的作业身份（/api/ui-split/* 按它寻址）。 */
  screenId: string;
  /** 编辑器开着（关着时不回源、不处理事件）。 */
  enabled: boolean;
  /** 只读演示态（未登录浏览内置演示）：拖动拆层框只在本地内存更新，不向后端发 moveBox 写请求。 */
  readOnly?: boolean;
}): {
  job: UiSplitJobView | null;
  jobs: UiSplitJobListRow[];
  running: boolean;
  refresh: () => void;
  /**
   * 给当前界面开一个拆层作业（POST /api/ui-split/start；已有进行中 = 后端原样返回，重复点无害）。
   * 失败抛后端给的原因（调用方显示），成功后经回源把作业拉进面板与浮窗。
   */
  start: () => Promise<void>;
  /** start 在途（按钮禁用，防重复提交）。 */
  starting: boolean;
  stop: () => Promise<void>;
  /** 用户审批待审结果（后端唯一规则，失败抛后端给的原因）：approve = 采用落层；reject = 驳回，元素回到待做等重抠。 */
  review: (action: "approve" | "reject", elementId: string, seq: number) => Promise<void>;
  /** 用户拖动元素框到新位置（原图像素，只平移；后端夹边界、走与 agent 改框同一入口，旧抠图按规则作废）。 */
  moveBox: (elementId: string, x: number, y: number, w: number, h: number) => Promise<void>;
  /**
   * 用户手动对一个元素抠图（含重抠）：与 agent 的 ui_split_extract 同一个后端入口与规则（提示词必填、图片字逐字含原文、从顶往下…），
   * 失败抛后端给的原因。prompt = 抠图提示词（必填）；removePrompt = 移除提示词（空 = 纯移除）。
   */
  extract: (elementId: string, prompt: string, removePrompt: string, rebuildRemovals?: UiSplitRebuildRemovalDraft[], expand?: UiSplitExtractExpand) => Promise<void>;
  /**
   * 批量抠图：后端按层级从顶往下逐元素提交，每个元素独立判定、各自回结果（被拒的带后端原因，不连累别的元素）。
   * 整个请求失败才抛；逐元素的拒绝在返回值里。
   */
  extractBatch: (items: UiSplitBatchItem[]) => Promise<UiSplitBatchResultRow[]>;
  /** 采纳作业级底图修补尝试（POST /api/ui-split/applyTask?jobId=&taskId=）。 */
  applyTask: (taskId: string) => Promise<void>;
  /** 文字元素：移除底图文字 → 采纳底图修补 → 重建文字图层 → 刷新。 */
  removeAndRebuildText: (elementId: string, params: UiSplitTextRebuildParams) => Promise<void>;
  /** 文字元素：仅按参数重建文字图层（POST /api/ui-split/text?jobId=），不跑底图移除。 */
  rebuildText: (elementId: string, params: UiSplitTextRebuildParams) => Promise<void>;
} {
  const { screenId, enabled, readOnly = false } = keys;
  const [job, setJob] = useState<UiSplitJobView | null>(null);
  const [jobs, setJobs] = useState<UiSplitJobListRow[]>([]);
  const [starting, setStarting] = useState(false);
  const seqRef = useRef(0);

  const refresh = useCallback(() => {
    if (!enabled) return;
    const seq = ++seqRef.current;
    void fetchUiSplitJobList(screenId)
      .then(async (list) => {
        if (seq !== seqRef.current) return;
        setJobs(list);
        const target = pickPanelJob(list);
        if (!target) {
          setJob(null);
          return;
        }
        const detail = await fetchUiSplitJobDetail(target.jobId);
        if (seq !== seqRef.current) return;
        setJob(detail);
      })
      .catch((e) => {
        console.error("ui-split job load failed", e);
      });
  }, [screenId, enabled]);

  /** 本端写落库后回源：先作废写前发出的在途回源（见 noteUiSplitWrite），再重取。 */
  const refreshAfterWrite = useCallback(() => {
    noteUiSplitWrite();
    refresh();
  }, [refresh]);

  useEffect(() => {
    refresh();
  }, [refresh]);

  useUiSplitEvents(screenId, enabled, refresh);

  const start = useCallback(async () => {
    if (!enabled || starting) return;
    setStarting(true);
    try {
      // costConfirmation：人工点击开工的确认标记（agent 路径才要求用户原话；后端只要求非空）
      await api("/api/ui-split/start", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ screenId, costConfirmation: "manual" }),
      });
      refreshAfterWrite();
    } finally {
      setStarting(false);
    }
  }, [screenId, enabled, starting, refreshAfterWrite]);

  const stop = useCallback(async () => {
    if (!job) return;
    await api(`/api/ui-split/stop?jobId=${encodeURIComponent(job.jobId)}`, {
      method: "POST",
    });
    refreshAfterWrite();
  }, [job, refreshAfterWrite]);

  const review = useCallback(
    async (action: "approve" | "reject", elementId: string, seq: number) => {
      if (!job) return;
      const route = action === "approve" ? "apply" : "reject";
      try {
        await api(
          `/api/ui-split/${route}?jobId=${encodeURIComponent(job.jobId)}` +
            `&elementId=${encodeURIComponent(elementId)}&seq=${seq}`,
          { method: "POST" }
        );
      } finally {
        // 成功或被后端拒绝都要回源：待审列表只由后端状态派生，拒绝说明界面拿的是旧快照，必须重取才能撤掉陈旧的「待审」项。
        refreshAfterWrite();
      }
    },
    [job, refreshAfterWrite]
  );

  const moveBox = useCallback(
    async (elementId: string, x: number, y: number, w: number, h: number) => {
      if (!job) return;
      const rx = Math.round(x);
      const ry = Math.round(y);
      const rw = Math.round(w);
      const rh = Math.round(h);
      if (readOnly) {
        setJob((prev) =>
          prev
            ? {
                ...prev,
                elements: prev.elements.map((el) =>
                  el.id === elementId ? { ...el, bbox: { x: rx, y: ry, w: rw, h: rh } } : el
                ),
              }
            : prev
        );
        return;
      }
      await api(
        `/api/ui-split/moveBox?jobId=${encodeURIComponent(job.jobId)}` +
          `&elementId=${encodeURIComponent(elementId)}&x=${rx}&y=${ry}&w=${rw}&h=${rh}`,
        { method: "POST" }
      );
      refreshAfterWrite();
    },
    [job, readOnly, refreshAfterWrite]
  );

  const extract = useCallback(
    async (elementId: string, prompt: string, removePrompt: string, rebuildRemovals?: UiSplitRebuildRemovalDraft[], expand?: UiSplitExtractExpand) => {
      if (!job) return;
      await api(
        `/api/ui-split/extract?jobId=${encodeURIComponent(job.jobId)}` +
          `&elementId=${encodeURIComponent(elementId)}`,
        {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({ prompt, removePrompt, rebuildRemovals, ...expand }),
        }
      );
      refreshAfterWrite();
    },
    [job, refreshAfterWrite]
  );

  const extractBatch = useCallback(
    async (items: UiSplitBatchItem[]): Promise<UiSplitBatchResultRow[]> => {
      if (!job) return [];
      const res = await api<{ results: UiSplitBatchResultRow[] }>(
        `/api/ui-split/extractBatch?jobId=${encodeURIComponent(job.jobId)}`,
        {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({ items }),
        }
      );
      refreshAfterWrite();
      return res.results;
    },
    [job, refreshAfterWrite]
  );

  const applyTask = useCallback(
    async (taskId: string) => {
      if (!job) return;
      try {
        await api(
          `/api/ui-split/applyTask?jobId=${encodeURIComponent(job.jobId)}&taskId=${encodeURIComponent(taskId)}`,
          { method: "POST" }
        );
      } finally {
        refreshAfterWrite();
      }
    },
    [job, refreshAfterWrite]
  );

  const textPayload = useCallback((elementId: string, params: UiSplitTextRebuildParams) => {
    const p = params.preserve;
    return {
      elementId,
      content: params.content,
      font: params.font || undefined,
      fontSize: params.fontSize,
      fill: p?.fill && p.fill.type !== "solid" ? p.fill : { type: "solid", color: params.color },
      stroke: p?.stroke ?? undefined,
      glow: p?.glow ?? undefined,
      shadow: p?.shadow ?? undefined,
      bold: p?.bold ?? undefined,
      italic: p?.italic ?? undefined,
      letterSpacing: p?.letterSpacing ?? undefined,
      lineHeight: p?.lineHeight ?? undefined,
      hAlign: p?.hAlign ?? "center",
      vAlign: p?.vAlign ?? "middle",
    };
  }, []);

  const rebuildText = useCallback(
    async (elementId: string, params: UiSplitTextRebuildParams) => {
      if (!job) return;
      await api(`/api/ui-split/text?jobId=${encodeURIComponent(job.jobId)}`, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify(textPayload(elementId, params)),
      });
      refreshAfterWrite();
    },
    [job, refreshAfterWrite, textPayload]
  );

  const removeAndRebuildText = useCallback(
    async (elementId: string, params: UiSplitTextRebuildParams) => {
      if (!job) return;
      const editRes = await api<{ ok: boolean; taskId: string }>(
        `/api/ui-split/edit?jobId=${encodeURIComponent(job.jobId)}`,
        {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({ elementId, prompt: params.removePrompt?.trim() ?? "" }),
        }
      );
      refreshAfterWrite();
      await waitForUiSplitTask(editRes.taskId);
      await api(
        `/api/ui-split/applyTask?jobId=${encodeURIComponent(job.jobId)}&taskId=${encodeURIComponent(editRes.taskId)}`,
        { method: "POST" }
      );
      await api(`/api/ui-split/text?jobId=${encodeURIComponent(job.jobId)}`, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify(textPayload(elementId, params)),
      });
      refreshAfterWrite();
    },
    [job, refreshAfterWrite, textPayload]
  );

  const running = job?.status === "running";
  return {
    job,
    jobs,
    running,
    refresh,
    start,
    starting,
    stop,
    review,
    moveBox,
    extract,
    extractBatch,
    applyTask,
    removeAndRebuildText,
    rebuildText,
  };
}
