import { useEffect, useRef } from "react";
import { api } from "../../api";
import { subscribeServerEvents } from "../../hooks/useServerEvents";
import type { UiSplitJobView } from "./useUiSplitJob";

/**
 * 拆 UI 回源请求的唯一入口（规约 §18：编辑器与节点卡徽章共用这一份，不各写一套）。
 *
 * 去重口径：同一 URL 在途时共用一个请求，但**只共用到"事件版本"为止**——
 * 在途期间若又来了新的 uisplit/reset 事件（版本号前进），那次调用排队，等在途结束后再发一次，
 * 保证拿到的是事件之后的状态（不会因为共享了旧响应而漏掉最后一次变更）。
 * 同一事件被多个订阅者（编辑器 + N 个节点卡）各转发一次，版本只前进一次（按 seq 去重）。
 */

let eventEpoch = 0;
let lastNotedSeq: number | null = null;

/** 收到 uisplit / reset 事件时调用。同一个 seq 只前进一次版本，多订阅者重复调用无副作用；reset 同 seq 时强制前进。 */
export function noteUiSplitEvent(seq: number, force = false): void {
  if (!force && seq === lastNotedSeq) return;
  lastNotedSeq = seq;
  eventEpoch += 1;
}

/**
 * 本端写落库成功后调用：写之前发出的在途回源不能再被写之后的回源共享（否则拿到写前的旧作业，
 * 拖动就从旧矩形出发、把刚改的框又改回去）。不依赖 SSE 回声——自己的写自己知道。
 */
export function noteUiSplitWrite(): void {
  eventEpoch += 1;
}

/** 事件过滤：本界面的 uisplit 事件，或 reset（全量失效）。 */
export function isUiSplitRefreshEvent(
  ev: { scope: string; screenId: string | null },
  screenId: string
): boolean {
  if (ev.scope === "reset") return true;
  if (ev.scope !== "uisplit") return false;
  if (ev.screenId != null && ev.screenId !== screenId) return false;
  return true;
}

interface Queued {
  load: () => Promise<unknown>;
  resolve: (v: unknown) => void;
  reject: (e: unknown) => void;
  done: Promise<unknown>;
}

interface Flight {
  /** 发起时的事件版本：之后版本前进过，新调用不能再共用它。 */
  epoch: number;
  promise: Promise<unknown>;
  queued: Queued | null;
}

const flights = new Map<string, Flight>();

function launch(key: string, load: () => Promise<unknown>): Promise<unknown> {
  const promise = new Promise<unknown>((res) => res(load()));
  const flight: Flight = { epoch: eventEpoch, promise, queued: null };
  flights.set(key, flight);
  const settle = () => {
    if (flights.get(key) === flight) flights.delete(key);
    const q = flight.queued;
    if (q) launch(key, q.load).then(q.resolve, q.reject);
  };
  promise.then(settle, settle);
  return promise;
}

function coalesce<T>(key: string, load: () => Promise<T>): Promise<T> {
  const f = flights.get(key);
  if (!f) return launch(key, load) as Promise<T>;
  if (f.epoch === eventEpoch) return f.promise as Promise<T>;
  // 在途期间事件版本已前进：排一次，等在途结束再发；同批排队的调用共享这一次
  if (!f.queued) {
    let resolve!: (v: unknown) => void;
    let reject!: (e: unknown) => void;
    const done = new Promise<unknown>((res, rej) => {
      resolve = res;
      reject = rej;
    });
    f.queued = { load, resolve, reject, done };
  }
  return f.queued.done as Promise<T>;
}

export interface UiSplitJobListRow {
  jobId: string;
  /** 作业所在的 screen 版本身份（作业绑定该版本的草稿）。 */
  versionKey: string;
  status: string;
  /** 当前阶段（list/omission_check/align/layering/cutout/text/finish，后端 StageOf 推出）。 */
  stage: string;
  /** 作业行修订号：作业自身任何变更（计数、状态）都会前进。 */
  revision: number;
  updatedAt: string;
}

/** 作业列表（本界面的全部作业；面板只认当前版本上的活作业）。 */
export function fetchUiSplitJobList(screenId: string): Promise<UiSplitJobListRow[]> {
  const url = `/api/ui-split/jobs?screenId=${encodeURIComponent(screenId)}`;
  return coalesce(url, () =>
    api<{ ok?: boolean; jobs?: UiSplitJobListRow[] }>(url).then((r) => r.jobs ?? [])
  );
}

/** 单个作业详情（元素、计数、日志；作业号全进程唯一，screenId 可选定位）。 */
export function fetchUiSplitJobDetail(jobId: string): Promise<UiSplitJobView | null> {
  const url = `/api/ui-split/job?jobId=${encodeURIComponent(jobId)}`;
  return coalesce(url, () =>
    api<{ ok?: boolean; job?: UiSplitJobView }>(url).then((r) => r.job ?? null)
  );
}

/**
 * 拆 UI 事件订阅：走页面级单通道（subscribeServerEvents，与 screens/任务共用一条 EventSource），
 * 收到本界面的 uisplit / reset 事件时版本前进并回源。无 EventSource 的环境（测试）跳过订阅。
 */
export function useUiSplitEvents(
  screenId: string | undefined,
  enabled: boolean,
  onRefresh: () => void
): void {
  const handlerRef = useRef(onRefresh);
  handlerRef.current = onRefresh;

  useEffect(() => {
    if (!enabled || !screenId) return;
    if (typeof EventSource === "undefined") return;
    return subscribeServerEvents((ev) => {
      if (!isUiSplitRefreshEvent(ev, screenId)) return;
      noteUiSplitEvent(ev.seq, ev.scope === "reset");
      handlerRef.current();
    });
  }, [enabled, screenId]);
}

/** 测试用：清空在途表与版本计数，避免用例之间串状态。 */
export function resetUiSplitRequestsForTest(): void {
  flights.clear();
  eventEpoch = 0;
  lastNotedSeq = null;
}

export interface UiSplitTaskStatus {
  taskId: string;
  status: string;
  error?: string | null;
}

/**
 * 等待指定 taskId 到终态（done 返回，failed/cancelled 抛错）。
 * 走单通道 SSE `subscribeServerEvents` 驱动回源 `GET /api/tasks?taskId=`，不起轮询循环（规约 §3）。
 */
export async function waitForUiSplitTask(taskId: string, timeoutMs = 300_000): Promise<void> {
  const url = `/api/tasks?taskId=${encodeURIComponent(taskId)}`;
  const check = () => api<UiSplitTaskStatus>(url);

  const first = await check();
  if (first.status === "done") return;
  if (first.status === "failed" || first.status === "cancelled") {
    throw new Error(first.error || first.status);
  }
  if (typeof EventSource === "undefined") {
    throw new Error(`task ${taskId} still ${first.status}`);
  }

  return new Promise<void>((resolve, reject) => {
    let settled = false;
    let inFlight = false;
    let queued = false;
    let off = () => {};

    const timer = globalThis.setTimeout(() => {
      finish(new Error(`task ${taskId} timed out`));
    }, timeoutMs);

    function finish(err?: unknown) {
      if (settled) return;
      settled = true;
      globalThis.clearTimeout(timer);
      off();
      if (err) reject(err);
      else resolve();
    }

    function pollOnce() {
      if (settled) return;
      if (inFlight) {
        queued = true;
        return;
      }
      inFlight = true;
      void check()
        .then((res) => {
          inFlight = false;
          if (settled) return;
          if (res.status === "done") {
            finish();
            return;
          }
          if (res.status === "failed" || res.status === "cancelled") {
            finish(new Error(res.error || res.status));
            return;
          }
          if (queued) {
            queued = false;
            pollOnce();
          }
        })
        .catch((err) => {
          inFlight = false;
          if (settled) return;
          finish(err);
        });
    }

    off = subscribeServerEvents((ev) => {
      if (ev.scope !== "tasks" && ev.scope !== "uisplit" && ev.scope !== "reset") return;
      if (ev.scope === "tasks" && ev.taskId != null && ev.taskId !== taskId) return;
      pollOnce();
    });
  });
}
