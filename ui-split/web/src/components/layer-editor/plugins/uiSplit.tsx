import type { UiSplitJobView } from "../useUiSplitJob";
import type { CanvasOverlayDef, PluginContribution } from "../shell/contract";
import { LAYER_EDITOR } from "../../../config/settings";
import { fmt, msg } from "../../../i18n/messages";
import { expandCropBox } from "../../../image/removeSplit";
import type { PendingCandidate } from "../panels/pending/pendingCandidates";
import type { UiSplitExpandReport } from "../panels/ui-split/UiSplitExtractForm";
import { variantImageUrl } from "../panels/ui-split/uiSplitViewModel";
import { UiSplitBoxesOverlay } from "../ui-split-boxes/UiSplitBoxesOverlay";
import { cropPreviewItems } from "../useRemoveSplitAction";
import type { UndoEntry } from "../useEditorLoop";

/**
 * 拆层框首次出现判据：新作业带着框进来，或同一作业从 0 个框变成 >0 个框（例如 Agent 刚调 ui_split_plan 写进框）时，
 * 必须第一时间把拆层框显隐拨回开启；已有框之后用户手动关掉显隐，后续同作业的改框/抠图不抢回开关。
 */
export function shouldRevealSplitBoxes(
  prev: { jobId: string | null; count: number },
  next: { jobId: string | null; count: number }
): boolean {
  if (next.count <= 0) return false;
  if (prev.jobId !== next.jobId) return true;
  return prev.count === 0;
}

/**
 * 拆层表单外扩预览（移除/抠图虚线预览框）：随拆层框显隐开关联动——
 * 用户关掉拆层框（showBoxes=false）时必须一并隐藏，不能只藏 bbox 却留着外扩虚线框在画布上。
 */
export function uiSplitExpandPreviewOf(
  job: UiSplitJobView | null,
  expand: UiSplitExpandReport | null,
  showBoxes: boolean
): ReturnType<typeof cropPreviewItems> | null {
  if (!showBoxes || !expand || !job) return null;
  const el = job.elements.find((x) => x.id === expand.elementId);
  if (!el) return null;
  const { width, height } = job.source;
  return cropPreviewItems(
    expandCropBox(el.bbox, width, height, expand.removeExpand),
    expandCropBox(el.bbox, width, height, expand.cutoutExpand)
  );
}

/**
 * 拆 UI 插件：只在该界面有拆 UI 作业时登记（无空状态——作业由宿主自动开工/agent 驱动）。
 * - 命令：AI ▸ 拆 UI（停止任务）；元素框显隐在图层面板「叠加层」组；
 * - 叠加层：原图像素 bbox 画元素框（颜色=状态：未做灰、进行中蓝、完成绿、放弃红虚线），框角标编号+名称，
 *   点击框 → 浮窗选中该元素 + 选中对应图层。
 *
 * 进度面板是编辑器画布上的独立浮窗（UiSplitFloatWindow，由 LayerEditor 挂载），
 * 不进右侧面板坞。拆 UI 作业进行中**不做只读门禁**：编辑器照常可编辑，草稿是可编辑的。
 */
export function useUiSplitPlugin(keys: {
  /** 界面 id；undefined = 还没选定界面（插件整体不登记）。 */
  screenId: string | undefined;
  job: UiSplitJobView | null;
  running: boolean;
  /** 元素框是否显示（状态在编辑器层，开关在图层面板「叠加层」组；默认开）。 */
  showBoxes: boolean;
  stop: () => void;
  selectedElementId: string | null;
  /** 点元素框：选中面板行 + （有图层时）选中对应图层。 */
  onPickElement: (elementId: string, elementName: string) => void;
  /** 待审候选（抠图产物叠在候选落点上）；界面派生，不进草稿。 */
  candidates: PendingCandidate[];
  /** 待审层显隐（界面状态，与图层面板的「待审」开关同一个值）。 */
  showCandidates: boolean;
  /** 拖动 / 缩放元素框落库（后端唯一规则）。 */
  moveBox: (elementId: string, x: number, y: number, w: number, h: number) => Promise<void>;
  /** 撤销栈入口（元素框拖动 / 缩放入栈）。 */
  record: (entry: UndoEntry) => void;
}): PluginContribution {
  const { screenId, job, running, showBoxes, stop, selectedElementId, onPickElement, candidates, showCandidates, moveBox, record } = keys;
  const hasJob = screenId != null && job != null;
  const t = msg().layerEditor.plugins.uiSplit;

  /** 待审叠加层：画在正式图层之上，半透明 + 虚线框，pointer-events 全关（不能被选中做像素编辑）。 */
  const candidateOverlay: CanvasOverlayDef | null =
    hasJob && showCandidates && candidates.length > 0
      ? {
          id: "uiSplitCandidates",
          render: ({ toScreen, zoom }) => {
            const stroke = Math.max(1, LAYER_EDITOR.uiSplit.boxStrokePx / Math.max(0.25, zoom));
            return (
              <>
                {candidates.map((c) => {
                  const p = toScreen(c.placeRect.x, c.placeRect.y);
                  const q = toScreen(c.placeRect.x + c.placeRect.w, c.placeRect.y + c.placeRect.h);
                  return (
                    <div
                      key={`${c.elementId}-${c.seq}`}
                      className="ui-split-candidate"
                      title={fmt(t.candidateTitle, { elementId: c.elementId, name: c.name })}
                      style={{
                        position: "absolute",
                        left: p.x,
                        top: p.y,
                        width: Math.max(2, q.x - p.x),
                        height: Math.max(2, q.y - p.y),
                        outline: `${stroke}px dashed var(--ui-split-wait)`,
                        pointerEvents: "none",
                      }}
                    >
                      <img src={variantImageUrl(c.variantId)} alt="" draggable={false} className="ui-split-candidate-img" />
                    </div>
                  );
                })}
              </>
            );
          },
        }
      : null;

  const overlay: CanvasOverlayDef | null = hasJob
    ? {
        id: "uiSplitBoxes",
        // 元素框含拖动手势（要 hooks），所以渲染成独立组件，不在这里内联
        render: ({ toScreen, zoom }) => (
          <UiSplitBoxesOverlay
            elements={job.elements}
            selectedElementId={selectedElementId}
            onPickElement={onPickElement}
            toScreen={toScreen}
            zoom={zoom}
            bounds={{ w: job.source.width, h: job.source.height }}
            canMove={running}
            moveBox={moveBox}
            record={record}
          />
        ),
      }
    : null;

  return {
    commands: hasJob
      ? [
          {
            id: "uiSplit.stop",
            title: t.stop,
            hint: t.stopHint,
            menu: { id: "ai", group: 1, order: 2, submenu: t.submenu },
            enabled: running,
            hidden: !running,
            run: stop,
          },
        ]
      : [],
    overlays: [
      ...(candidateOverlay ? [candidateOverlay] : []),
      ...(hasJob && showBoxes && overlay ? [overlay] : []),
    ],
  };
}
