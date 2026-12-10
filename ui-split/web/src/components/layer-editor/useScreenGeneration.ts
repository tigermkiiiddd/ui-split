import { useEffect, useRef, useState } from "react";
import { clientLog, fetchActiveScreenTasks, fetchScreenTaskList, type ScreenTaskRecord } from "../../api";
import { useServerEvents } from "../../hooks/useServerEvents";

/** 界面的整屏生图态（MOSS 版面出图）：generating = 有任务在跑；failed = 最新一条记录是失败/取消；none = 不显示。 */
export type ScreenGenerationState =
  | {
      kind: "generating";
      taskId: string;
      /** pending / running / downloading */
      status: string;
      downloadReceivedBytes: number | null;
      downloadTotalBytes: number | null;
    }
  | { kind: "failed"; error: string }
  | { kind: "none" };

export const NO_GENERATION: ScreenGenerationState = { kind: "none" };

/**
 * 是否为整屏生图任务（MOSS 版面出图 role=ui_generate，或无角色的普通生图）。
 * 排除拆层抠图（remove_split）/ 局部编辑（editor_inpaint）/ 扩图（editor_outpaint），
 * 避免拆层进行中误把编辑器盖上整屏生图遮罩。
 */
export function isScreenGenerateTask(rec: ScreenTaskRecord): boolean {
  return !rec.role || rec.role === "ui_generate";
}

/**
 * 由 active / list 两份后端数据派生整屏生图态（纯函数，前端不存权威态）。
 * 只认整屏生图任务（isScreenGenerateTask）：
 * - 有在跑任务 → generating（取最新一条，含排队/生成/下载相位与下载进度）；
 * - 否则最新一条记录 failed/cancelled → failed（error 为空时给空串，文案层自行处理）；
 * - 其余 → none。
 */
export function deriveGenerationState(
  active: readonly ScreenTaskRecord[],
  list: readonly ScreenTaskRecord[]
): ScreenGenerationState {
  const activeGen = active.find(isScreenGenerateTask);
  if (activeGen) {
    return {
      kind: "generating",
      taskId: activeGen.taskId,
      status: activeGen.status,
      downloadReceivedBytes: activeGen.downloadReceivedBytes ?? null,
      downloadTotalBytes: activeGen.downloadTotalBytes ?? null,
    };
  }
  const newest = list.find(isScreenGenerateTask);
  if (newest && (newest.status === "failed" || newest.status === "cancelled")) {
    return { kind: "failed", error: newest.error ?? "" };
  }
  return NO_GENERATION;
}

/**
 * 订阅某界面的整屏生图态：挂载时拉一次，之后只在本界面的 tasks / screens（或 reset）SSE 事件到达时重拉。
 * screenId 为 null（占位界面或未登录门禁）时不发任何请求、恒返回 NO_GENERATION。
 * 同一时刻至多一对在途请求；在途期间到达的事件合并成**一次**尾随重拉（不叠加、不排队堆积）。
 * 不轮询；取数失败静默（下一次事件会再取）。
 */
export function useScreenGeneration(screenId: string | null): ScreenGenerationState {
  const [state, setState] = useState<ScreenGenerationState>(NO_GENERATION);
  const refetchRef = useRef<() => void>(() => {});

  useEffect(() => {
    setState(NO_GENERATION);
    if (!screenId) {
      refetchRef.current = () => {};
      return;
    }
    let alive = true;
    let inFlight = false;
    let again = false;
    const load = (): void => {
      if (inFlight) {
        again = true;
        return;
      }
      inFlight = true;
      Promise.all([fetchActiveScreenTasks(screenId), fetchScreenTaskList(screenId)])
        .then(([active, list]) => {
          if (alive) setState(deriveGenerationState(active, list));
        })
        .catch((err: unknown) => {
          clientLog("image.layerEditor", "screen generation fetch failed", { screenId, error: String(err) }); // i18n-exempt: 发给 clientLog 的日志文本
        })
        .finally(() => {
          inFlight = false;
          if (again && alive) {
            again = false;
            load();
          }
        });
    };
    refetchRef.current = load;
    load();
    return () => {
      alive = false;
    };
  }, [screenId]);

  useServerEvents((ev) => {
    if (!screenId) return;
    if (ev.scope === "reset") {
      refetchRef.current();
      return;
    }
    if (ev.screenId !== screenId) return;
    if (ev.scope === "tasks" || ev.scope === "screens") refetchRef.current();
  });

  return state;
}
