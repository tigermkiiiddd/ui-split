import { useEffect, useState } from "react";
import type { UiSplitAttemptView, UiSplitElementView, UiSplitExtractExpand } from "../../useUiSplitJob";
import { fmt } from "../../../../i18n/format";
import { useMessages } from "../../../../i18n/useMessages";
import { clientLog, fetchProviders, peekProvidersCache } from "../../../../api";
import { resolvedTaskModel } from "../../../../graph/modelTasks";
import type { ModelCapabilities } from "../../../../types";
import { CropExpandRow } from "../../AiRemoveSplitModal";
import type { ExtractDraft } from "./extractDrafts";

/**
 * 展开详情里的「手动抠图」表单：改抠图提示词 / 移除提示词，点按钮提交这个元素的抠图（已采用的元素是重抠）。
 * 与 agent 的 ui_split_extract 是同一个后端入口与规则——这里只收字、发请求、如实显示后端给的拒绝原因，不校验、不兜底。
 * 提示词是受控值（草稿由面板持有，批量抠图读同一份）：用户改过 = 草稿，没改过 = 当前看的那次尝试记录的提示词。
 * 外扩滑条与手动拆图弹窗同控件、同门控（remove_split 模型声明 cropExpandRange 才显示），随重抠带 removeCropExpand / cutoutCropExpand。
 */
/** 外扩滑条当前值（报给画布做这个元素的外扩预览框）。 */
export interface UiSplitExpandReport {
  elementId: string;
  removeExpand: number;
  cutoutExpand: number;
}

export function UiSplitExtractForm({
  element: e,
  value,
  onChange,
  onExtract,
  onExpandChange,
  shownAttempt,
}: {
  element: UiSplitElementView;
  value: ExtractDraft;
  onChange: (next: ExtractDraft) => void;
  onExtract: (elementId: string, prompt: string, removePrompt: string, rebuildRemovals?: { elementId: string; removePrompt: string }[], expand?: UiSplitExtractExpand) => Promise<void>;
  onExpandChange?: (report: UiSplitExpandReport | null) => void;
  /** 展示中的那次尝试（滑条初值取它上次用的外扩倍数）；无尝试 = null。 */
  shownAttempt?: UiSplitAttemptView | null;
}) {
  const shownSeq = shownAttempt?.seq ?? null;
  const m = useMessages();
  const ui = m.layerEditorPanels.uiSplit;
  const f = ui.extractForm;
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  // 智能重建的移除提示词草稿，键 = 目标元素 id + 移除链元素 id（同一个链元素在不同目标下互不串）。
  const [chainDrafts, setChainDrafts] = useState<Record<string, string>>({});
  const [useRebuild, setUseRebuild] = useState(false);
  useEffect(() => {
    setUseRebuild(false);
  }, [e.id]);
  // 外扩能力：remove_split 在当前通道下后端解析到的模型（与 useRemoveSplitAction 同口径，未解析 = null）
  const [cropCaps, setCropCaps] = useState<ModelCapabilities | null>(
    () => resolvedTaskModel(peekProvidersCache(), "remove_split")?.model.capabilities ?? null
  );
  useEffect(() => {
    let alive = true;
    fetchProviders()
      .then((r) => {
        if (alive) setCropCaps(resolvedTaskModel(r, "remove_split")?.model.capabilities ?? null);
      })
      .catch((err: unknown) => {
        clientLog("image.layerEditor", "providers load failed", { error: String(err) });
      });
    return () => {
      alive = false;
    };
  }, []);
  const cropExpandRange = cropCaps?.cropExpandRange ?? null;
  const [removeExpand, setRemoveExpand] = useState(1);
  const [cutoutExpand, setCutoutExpand] = useState(1);
  // 能力加载到时用模板默认值（providers 声明 cropExpandDefault，即 1.2）；缺失回落到区间下限
  useEffect(() => {
    const range = cropCaps?.cropExpandRange;
    if (!range) return;
    const def = cropCaps?.cropExpandDefault ?? range.min;
    // 初值：展示中的那次尝试上次用的倍数（抠图参数缓存）；没有记录 = 模板默认
    setRemoveExpand(shownAttempt?.removeCropExpand ?? def);
    setCutoutExpand(shownAttempt?.cutoutCropExpand ?? def);
    // 只在能力加载 / 切换展示的尝试时重置，不随 shownAttempt 对象引用变化重置用户拖动的值
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [cropCaps, shownSeq, e.id]);
  // 外扩预览：把当前倍数报给调用方（画布上画这个元素的两个预览框）；收起/卸载/无滑条时报 null
  useEffect(() => {
    if (!onExpandChange || !cropExpandRange) return;
    onExpandChange({ elementId: e.id, removeExpand, cutoutExpand });
    return () => onExpandChange(null);
  }, [onExpandChange, cropExpandRange, e.id, removeExpand, cutoutExpand]);

  const redo = e.state === "done";
  const inFlight = e.liveState === "running";
  // 移除链非空时允许用户显式勾选走智能重建链；默认不勾选，直接走普通重抠。
  const chain = e.rebuildChain ?? [];
  const rebuildActive = chain.length > 0 && useRebuild;
  const chainKey = (elementId: string) => `${e.id}|${elementId}`;

  const submit = async () => {
    if (busy) return;
    setBusy(true);
    setError(null);
    try {
      const rebuildRemovals = rebuildActive
        ? chain.map((k) => ({ elementId: k.elementId, removePrompt: chainDrafts[chainKey(k.elementId)] ?? "" }))
        : undefined;
      const expand = cropExpandRange ? { removeCropExpand: removeExpand, cutoutCropExpand: cutoutExpand } : undefined;
      await onExtract(e.id, value.cutout, value.remove, rebuildRemovals, expand);
    } catch (err) {
      setError(err instanceof Error ? err.message : String(err));
    } finally {
      setBusy(false);
    }
  };

  return (
    <div className="ui-split-extract">
      <label className="ui-split-extract-field">
        <span>{f.cutoutLabel}</span>
        <textarea
          rows={2}
          value={value.cutout}
          placeholder={e.text ? fmt(f.cutoutTextPlaceholder, { text: e.text }) : f.cutoutPlaceholder}
          onChange={(ev) => onChange({ ...value, cutout: ev.target.value })}
        />
      </label>
      <label className="ui-split-extract-field">
        <span>{f.removeLabel}</span>
        <textarea rows={2} value={value.remove} onChange={(ev) => onChange({ ...value, remove: ev.target.value })} />
      </label>
      {chain.length > 0 && (
        <label className="ui-split-extract-rebuild-toggle" title={f.useRebuildTip}>
          <input
            type="checkbox"
            checked={useRebuild}
            disabled={busy || inFlight}
            onChange={(ev) => setUseRebuild(ev.target.checked)}
          />
          <span>{f.useRebuildLabel}</span>
        </label>
      )}
      {rebuildActive && (
        <div className="ui-split-extract-rebuild">
          <div className="ui-split-extract-rebuild-note">
            {fmt(f.rebuildNote, {
              chain: chain.map((k) => fmt(f.elementRef, { id: k.elementId, name: k.name })).join(ui.listSeparator),
              id: e.id,
            })}
          </div>
          {chain.map((k) => (
            <label key={k.elementId} className="ui-split-extract-field">
              <span>{fmt(f.rebuildRemoveLabel, { id: k.elementId, name: k.name })}</span>
              <textarea
                rows={2}
                value={chainDrafts[chainKey(k.elementId)] ?? ""}
                onChange={(ev) =>
                  setChainDrafts((prev) => ({ ...prev, [chainKey(k.elementId)]: ev.target.value }))
                }
              />
            </label>
          ))}
        </div>
      )}
      {e.rebuild?.status === "running" && (
        <div className="ui-split-extract-rebuild-progress" role="status">
          {fmt(f.rebuildProgress, {
            steps: e.rebuild.steps
              .map((s) =>
                fmt(f.rebuildStep, {
                  id: s.elementId,
                  status: s.status === "done" ? f.stepDone : s.status === "running" ? f.stepRunning : f.stepPending,
                })
              )
              .join(" → "),
            id: e.id,
          })}
        </div>
      )}
      {e.rebuild?.status === "failed" && (
        <div className="ui-split-extract-error" role="alert">
          {fmt(f.rebuildFailed, { error: e.rebuild.error ?? f.unknownReason })}
        </div>
      )}
      {cropExpandRange && (
        <>
          <CropExpandRow
            label={m.layerEditor.removeSplit.removeExpandLabel}
            value={removeExpand}
            range={cropExpandRange}
            size={null}
            disabled={busy || inFlight}
            onChange={setRemoveExpand}
          />
          <CropExpandRow
            label={m.layerEditor.removeSplit.cutoutExpandLabel}
            value={cutoutExpand}
            range={cropExpandRange}
            size={null}
            disabled={busy || inFlight}
            onChange={setCutoutExpand}
          />
        </>
      )}
      <div className="ui-split-extract-actions">
        <button
          type="button"
          className="ui-split-extract-go"
          disabled={busy || inFlight}
          title={
            inFlight
              ? f.inFlightTip
              : rebuildActive
                ? f.rebuildTip
                : redo
                  ? f.redoTip
                  : f.submitTip
          }
          onClick={() => void submit()}
        >
          {inFlight
            ? f.inFlight
            : busy
              ? f.submitting
              : rebuildActive
                ? f.rebuild
                : redo
                  ? f.redo
                  : e.attempts.length > 0
                    ? f.extractAgain
                    : f.extract}
        </button>
      </div>
      {error && (
        <div className="ui-split-extract-error" role="alert">
          {error}
        </div>
      )}
    </div>
  );
}
