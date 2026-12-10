import { fmt } from "../../i18n/format";
import { useMessages } from "../../i18n/useMessages";
import { useScreenGeneration, type ScreenGenerationState } from "./useScreenGeneration";
import "./GenerationStatus.css";

type GeneratingState = Extract<ScreenGenerationState, { kind: "generating" }>;

/** 下载阶段且已知总字节时返回 0..100 百分比；其余返回 null（走不定长进度条）。 */
export function downloadProgressPct(state: GeneratingState): number | null {
  if (state.status !== "downloading") return null;
  const total = state.downloadTotalBytes;
  if (total == null || total <= 0) return null;
  const received = Math.max(0, state.downloadReceivedBytes ?? 0);
  return Math.min(100, Math.round((received / total) * 100));
}

function generationPhaseLabel(
  state: GeneratingState,
  m: ReturnType<typeof useMessages>["layerEditor"]["generation"],
  pct: number | null
): string {
  if (state.status === "pending") return m.queued;
  if (state.status === "downloading") {
    return pct !== null ? fmt(m.downloadingPct, { pct }) : m.downloading;
  }
  return m.generating;
}

/**
 * 顶栏中段的整屏生成状态（只读展示，嵌在 MenuBar.center）。
 * 状态由外层 useScreenGeneration 从后端 tasks 派生并传入，避免顶栏与舞台遮罩重复拉接口。
 */
export function GenerationStatusBanner({ state }: { state: ScreenGenerationState }) {
  const m = useMessages().layerEditor.generation;

  if (state.kind === "generating") {
    const pct = downloadProgressPct(state);
    return (
      <div className="gen-status gen-status--running" role="status">
        <span className="gen-status__spinner" aria-hidden="true" />
        <span>{generationPhaseLabel(state, m, pct)}</span>
        <span className="gen-status__id">{state.taskId.slice(0, 8)}</span>
      </div>
    );
  }
  if (state.kind === "failed") {
    return (
      <div className="gen-status gen-status--failed" role="status" title={state.error ?? undefined}>
        <span>{state.error ? fmt(m.failed, { detail: state.error }) : m.failedNoDetail}</span>
      </div>
    );
  }
  return null;
}

/**
 * 舞台顶部居中的轻量生图 loading 条（MOSS 版面出图期间悬浮在顶部一小条，不遮挡画面、pointer-events:none 不拦截画布操作）。
 * 失败态不显示（错误由顶栏与 Agent 对话提示）。
 */
export function GenerationStageOverlay({
  state,
  rulerVisible = false,
}: {
  state: ScreenGenerationState;
  rulerVisible?: boolean;
}) {
  const m = useMessages().layerEditor.generation;
  if (state.kind !== "generating") return null;

  const pct = downloadProgressPct(state);
  const label = generationPhaseLabel(state, m, pct);

  return (
    <div
      className={`le-gen-float${rulerVisible ? " with-ruler" : ""}`}
      role="status"
      aria-live="polite"
      title={m.stageHint}
    >
      <div className="le-gen-float__row">
        <span className="gen-status__spinner" aria-hidden="true" />
        <span className="le-gen-float__text">{label}</span>
        <span className="gen-status__id">{state.taskId.slice(0, 8)}</span>
      </div>
      <div className="le-gen-float__bar">
        {pct !== null ? (
          <div className="le-gen-float__fill" style={{ width: `${pct}%` }} />
        ) : (
          <div className="le-gen-float__fill le-gen-float__fill--indeterminate" />
        )}
      </div>
    </div>
  );
}

/**
 * 自包含顶栏生成状态组件（内部订阅 useScreenGeneration）。
 */
export function GenerationStatus({ screenId }: { screenId: string }) {
  const state = useScreenGeneration(screenId);
  return <GenerationStatusBanner state={state} />;
}
