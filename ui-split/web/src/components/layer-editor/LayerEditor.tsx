import { useCallback, useEffect, useMemo, useRef, useState, type ReactNode } from "react";
import { createPortal } from "react-dom";
import { clientLog, downloadAssetPackage, downloadProjectFile, fetchProviders, fetchScreen, peekProvidersCache, saveScreenCanvasSize } from "../../api";
import { resolvedTaskModel } from "../../graph/modelTasks";
import { LAYER_EDITOR } from "../../config/settings";
import {
  duplicateLayer,
  layerById,
  lockedRefusal,
  mergeDownDoc,
  mergeDownPlanOf,
  mergeDownSidesOf,
  mergedBottomPatch,
  moveLayerOrder,
  newBlankLayer,
  newCurveLayer,
  removeLayer,
  toggleMaskEnabled,
  updateLayer,
  rasterizeSmartLayerDoc,
  emptyDoc,
} from "../../image/layerDoc";
import { loadPixelCanvas } from "../../image/pixelSource";
import { psdFileNameOf } from "../../image/psdLayers";
import {
  composeDocCanvas,
  drawPixelLayer,
  tightenCanvas,
} from "../../image/layerCompose";
import { measureOutpaintPads } from "../../image/outpaintPads";
import {
  createBuffer,
  pastePlacement,
  type Rect,
} from "../../image/layerPixels";
import {
  loadGuideViewPrefs,
  saveGuideViewPrefs,
  type Guide,
} from "../../image/guides";
import {
  loadGridPrefs,
  saveGridPrefs,
  type PixelGrid,
} from "../../image/pencil";
import { loadWandPrefs, type WandPrefs } from "../../image/magicWand";
import { selectionBoundsOf } from "../../image/selection";
import { LayerStage } from "./LayerStage";
import { Navigator } from "./Navigator";
import { UiSplitFloatWindow } from "./UiSplitFloatWindow";
import { useMossBoxes } from "./moss-boxes/useMossBoxes";
import { CurveEditorModal } from "./CurveEditorModal";
import type { ProvidersResponse } from "../../types";
import {
  fitView,
  useEditorLoop,
  useStageSize,
  ZOOM_STEPS,
  type EditorTool,
} from "./useEditorLoop";
import { useEditorKeyboard } from "./useEditorKeyboard";
import {
  claimPasteOwner,
  decidePaste,
  isTopPasteOwner,
  releasePasteOwner,
  type PasteDecision,
} from "./pasteImage";
import { useEditorGestures } from "./useEditorGestures";
import { ToolGroupRail } from "./tools/ToolGroupRail";
import { modeForGroup, rememberMode, TOOL_GROUPS, type LastModes, type ToolGroup } from "./tools/toolGroups";
import { PanelDock } from "./shell/PanelDock";
import { CanvasSizeDialog } from "./CanvasSizeDialog";
import { CanvasPresetPicker } from "./CanvasPresetPicker";
import { GenerationStageOverlay, GenerationStatusBanner } from "./GenerationStatus";
import { useScreenGeneration } from "./useScreenGeneration";
import { agentCanvasSizeOf, syncedCanvasDoc } from "./agentCanvasSize";
import { switchedDraftScope } from "./draftVersionSwitch";
import { useServerEvents } from "../../hooks/useServerEvents";
import {
  drawResampled,
  loadResampleMode,
  modeForDraw,
  type ResampleMode,
} from "../../image/resample";
import { canvasResizeOffset, DEFAULT_CANVAS_ANCHOR, resizeCanvasDoc, shiftGuides, type CanvasAnchor } from "../../image/canvasSize";
import { bakeImageDoc, scaleGuides } from "../../image/imageSize";
import { trackCanvasResize, trackImageResize } from "../../image/resizeTrack";
import { ImageSizeDialog } from "./ImageSizeDialog";
import { AiRemoveSplitModal } from "./AiRemoveSplitModal";
import { useRemoveSplitAction } from "./useRemoveSplitAction";
import type { UiSplitExpandReport } from "./panels/ui-split/UiSplitExtractForm";
import { AiInpaintModal } from "./AiInpaintModal";
import { AiOutpaintModal } from "../image-node/AiOutpaintModal";
import { useAiOutpaintAction } from "./useAiOutpaintAction";
import { useInpaintAction } from "./useInpaintAction";
import { EditorOptionsBar } from "./EditorOptionsBar";
import { ContextualTaskBar } from "./ContextualTaskBar";
import { MenuBar } from "./shell/MenuBar";
import { buildMenus, mergeContributions, requireCommand } from "./shell/commands";
import { CommandButton } from "./shell/CommandButton";
import { useFilePlugin } from "./plugins/file";
import { useEditPlugin } from "./plugins/edit";
import { useSelectPlugin } from "./plugins/select";
import { useImagePlugin } from "./plugins/image";
import { useLayerPlugin } from "./plugins/layer";
import { useViewPlugin } from "./plugins/view";
import { useAiPlugin } from "./plugins/ai";
import { shouldRevealSplitBoxes, uiSplitExpandPreviewOf, useUiSplitPlugin } from "./plugins/uiSplit";
import { useMossBoxesPlugin } from "./plugins/mossBoxes";
import { agentContribution } from "./plugins/agent";
import { useAgentConversationAvailable } from "../agent/AgentConversationContext";
import { useTextBoxPlugin } from "./plugins/textBox";
import { useTextLayer } from "./useTextLayer";
import { useUiSplitJob, EMPTY_UI_SPLIT_JOB_VIEW } from "./useUiSplitJob";
import { useLayerDraftLifecycle } from "./useLayerDraftLifecycle";
import type { LayerDraftScope } from "../../image/layerDraft";
import { pendingCandidatesOf } from "./panels/pending/pendingCandidates";
import { fmt, msg } from "../../i18n/messages";
import { useMessages } from "../../i18n/useMessages";
/**
 * 图片编辑器（简易 PS）：全屏模态，**改的是图片内容本身**。
 *
 * 三个工具的纪律（按下的路由表在 `useEditorLoop.routePointerDown`，安全网
 * `pointerRouting.test.ts`；工具集组成见 `tools/toolGroups.ts`）：
 * - **框选 / 椭圆（M）**：只管选区。拖 = 拉新选区；在选区里拖 = 挪选区框（蚂蚁线动、像素不动）。
 *   Shift = 加选、Alt = 减选、Shift+Alt = 交叉。
 * - **移动（V）**：只管内容。有选区拖 = 搬那块像素（Alt = 复制）；无选区拖 = 搬整层。
 *   方向键 = 微调：网格吸附开按格距走一格，关 = 1 画布像素；浮动块优先，否则动选中层。
 * - **文字（T）**：不经过路由表，画布点击 = 新建文字图层（落层在 useEditorGestures 顶部）。
 *
 * 绘图类（画笔/铅笔/橡皮/取色/油漆桶/渐变/形状）与整层变换类（缩放/斜切）不属于拆层工作流，
 * 已随工具集收缩整体删除；内容缩放统一走浮动块手柄（抠起选区后拖手柄）。
 *
 * 其余能力：粘贴 = 新图层；删除 = 选区像素清成透明；浮动块（抠起的那块像素）可缩放，
 * Enter 落定 / Esc 取消。
 *
 * 参考图叠图（右栏顶部）：选版本栈里另一版半透明铺满画布对照描摹——只辅助不参与保存，退出即丢。
 * 标尺与参考线（PS 口径）：上/左标尺（Ctrl+R）往画布拖出参考线（横/纵），拖动改位、拖回标尺
 * 或拖出画布删除、Alt+拖换向；移动/拉选区自动吸线；Ctrl+; 显隐。参考线随草稿持久化，
 * 不进 LayerDoc（不是像素，导出合成不参与）。
 *
 * 整体移动保留（"移动"工具在没有选区时作用于整层），内容编辑与整层移动用同一套手势区分：
 * 指针在选区里 → 动像素；不在选区里 → 动整层。
 */

/** 上一次选中的工具（模块级）：sequence 切帧走 key={帧号} 整编辑器重挂，工具靠它跨重挂保住（切帧不换工具）。 */
let lastEditorTool: EditorTool = "select";
/** 各工具上次用的模式（模块级，同上：跨重挂保住）。 */
let lastToolModes: LastModes = {};

/** 状态栏「?」的操作速查（悬停提示）。工具键位是 Photoshop 键位，单源在 tools/toolGroups.ts。 */
/** 状态栏「?」的操作速查文案（取用时才求值，跟随界面语言）。 */
const helpText = () => msg().layerEditor.editor.helpLines.join("\n");

/**
 * M2 脚手架的入参口径：`screenId` 是拆 UI 作业与 AI 动作的作业身份（/api/ui-split/* 与任务通道按它寻址）；
 * 版本草稿（draftScope）、另存回调、参考图候选等版本身份链路随 screens 版本栈契约接回。
 */
export function LayerEditor({
  screenId,
  loadingProject = false,
  onLoadDemo,
  onOpenSettings,
  topbarExtras,
  syncing = false,
}: {
  /** 编辑的界面 id：拆 UI 作业与 AI 动作的寻址身份；占位值 "default" = 尚未选定界面（后端会拒绝写操作）。 */
  screenId: string;
  /** 外部工程加载中（导入工程 / 加载演示项目）：叠加通用加载遮罩。 */
  loadingProject?: boolean;
  /** 首屏尺寸选择器里的「加载演示项目」回调。 */
  onLoadDemo?: () => void;
  /** 打开设置（API/模型配置）：给了才在顶栏渲染 ⚙ 设置入口；宿主决定弹层怎么挂。 */
  onOpenSettings?: () => void;
  /** 菜单栏右端最前面的宿主入口（界面选择器 / 新建界面 / 导入 / 语言）：本组件不实现它们，只排位。 */
  topbarExtras?: ReactNode;
  /** 本地备份同步进行中：复用舞台加载遮罩（le-stage-loading）展示同步提示。 */
  syncing?: boolean;
}) {
  const m = useMessages().layerEditor;
  const canReadScreen = true;
  /** 撤销/重做画布级条目时回写参考线（实现在下方参考线状态声明之后注入，见 restoreGuidesRef）。 */
  const restoreGuidesRef = useRef<(g: Guide[]) => void>(() => {});
  // 占位文档：装载完成前（以及占位界面 "default" / 草稿打开失败）的本地画布；真实界面的文档
  // 由版本草稿链路 open 后 replaceDoc 装进来（见下方「版本草稿装载」）。
  const [placeholderDoc] = useState(() => emptyDoc(LAYER_EDITOR.newCanvasSidePx, LAYER_EDITOR.newCanvasSidePx));
  const loop = useEditorLoop(placeholderDoc, (g) => restoreGuidesRef.current(g));
  const { doc, view, setView } = loop;
  const stageRef = useRef<HTMLDivElement>(null);
  const stage = useStageSize(stageRef);

  /** 拆 UI 作业（G 包）：画布浮窗的数据源。uisplit 事件回源，不轮询；作业进行中编辑器不设只读门禁。 */
  const uiSplit = useUiSplitJob({ screenId, enabled: canReadScreen && screenId !== "default", readOnly: false });
  const uiSplitRunning = uiSplit.running;
  /**
   * 拆层框显隐：默认开启（不读跨界面 localStorage 的旧关闭值，避免上一次关掉后新界面/刚 plan 的拆层框不显示）；
   * 作业首次写入 split 框（0 → >0 或新作业带框）时自动显出，用户仍可经顶栏开关随时手动隐藏。
   */
  const [showUiSplitBoxes, setShowUiSplitBoxes] = useState(true);
  const prevUiSplitBoxesRef = useRef<{ jobId: string | null; count: number }>({ jobId: null, count: 0 });
  const uiSplitJobId = uiSplit.job?.jobId ?? null;
  const uiSplitElementCount = uiSplit.job?.elements.length ?? 0;
  useEffect(() => {
    const prev = prevUiSplitBoxesRef.current;
    prevUiSplitBoxesRef.current = { jobId: uiSplitJobId, count: uiSplitElementCount };
    if (shouldRevealSplitBoxes(prev, { jobId: uiSplitJobId, count: uiSplitElementCount })) {
      setShowUiSplitBoxes(true);
    }
  }, [uiSplitJobId, uiSplitElementCount]);
  const [uiSplitSelected, setUiSplitSelected] = useState<string | null>(null);
  /** 拆层表单外扩滑条当前值（画布预览用；表单收起 = null）。 */
  const [uiSplitExpand, setUiSplitExpand] = useState<UiSplitExpandReport | null>(null);
  /** 待审候选（界面派生，只读）：抠出未采用的结果；显隐是界面状态，不落后端。 */
  const uiSplitCandidates = useMemo(() => pendingCandidatesOf(uiSplit.job), [uiSplit.job]);
  const [showUiSplitCandidates, setShowUiSplitCandidates] = useState(true);
  /** 有拆层作业（且不是占位界面）才有框可显隐：顶栏那组开关只在这时给。 */
  const hasUiSplitJob = screenId !== "default" && uiSplit.job != null;

  /** 工具：选区（框 bbox） / 移动（搬像素或整层） / 文字（落层）。初值取上次选的工具（跨重挂保留）。 */
  const [tool, setToolRaw] = useState<EditorTool>(lastEditorTool);
  /** 各工具上次用的模式（点工具栏图标 / 按工具字母键回到它）。 */
  const [lastModes, setLastModes] = useState<LastModes>(lastToolModes);
  /** 选工具统一走这里：写状态的同时记到模块级，重挂后初值就能接上。 */
  const setTool = (t: EditorTool) => {
    lastEditorTool = t;
    lastToolModes = rememberMode(lastToolModes, t);
    setToolRaw(t);
    setLastModes(lastToolModes);
  };
  /** 椭圆选框的边缘口径：硬切（二值）| 柔化（掩码带过渡 alpha）。 */
  const [softSelection, setSoftSelection] = useState(false);
  const [spaceDown, setSpaceDown] = useState(false);
  /** 缩放重采样模式（PS 图像插值）：默认邻近（像素画硬边）。localStorage 常驻。 */
  const [resample] = useState<ResampleMode>(() => loadResampleMode());
  /** 尺寸对话框：画布大小（只改画布）/ 图像大小（画布+内容等比烘焙）；null = 关着。 */
  const [sizeDialog, setSizeDialog] = useState<"canvas" | "image" | null>(null);
  /** AI 扩图浮层状态由 aiOutpaint hook 管（open/loading 都在那边，这里不重复存一份）。 */
  const [notice, setNotice] = useState<string | null>(null);

  /* ===== 版本草稿装载（文档装载链路接回）=====
     真实界面（screenId ≠ "default"）：先取 screen 拿当前版本身份（screens.current_version_id 即
     草稿键的 versionKey），再经 useLayerDraftLifecycle open 后端草稿——种子由后端按该版本生成
     （版本自带 layerDoc 用之，否则代表图单层底图），open 完成后 replaceDoc 装进编辑器，
     撤销/重做与每一步提交随挂上的 sink 走草稿链路。装载期间编辑器照常显示（占位画布），
     失败（后端不可达 / 界面没版本）保留占位文档 + 提示条，不炸；"default" 不挂草稿，纯本地编辑照旧。 */
  const realScreenId = screenId === "default" ? null : screenId;
  /** 整屏生图态（MOSS 版面出图，由后端 tasks SSE 驱动）：顶栏状态条与舞台 loading 遮罩共用这一份订阅，避免重复请求。 */
  const generation = useScreenGeneration(realScreenId && canReadScreen ? realScreenId : null);
  /**
   * 画布区域当前视图：false=图层画布（默认）/ true=MOSS 版面 JSON。
   * 两者占同一块 `.le-stage-wrap`，切换而非叠加（用户定稿「完全放下画布上」）。
   * 只是界面状态，不持久化——每次进编辑器都从画布开始。
   */
  /** MOSS 版面框（screens.layout_json，画在画布上）：显隐/编辑/选中/落库都在这里，插件与侧栏面板共用。 */
  const moss = useMossBoxes(
    realScreenId,
    (reason) => setNotice(fmt(msg().layerEditor.plugins.mossBoxes.saveFailed, { reason })),
    loop.recordEntry,
    false,
  );
  /** 当前生效的草稿键；undefined = 还没解析出来（装载中/失败）或占位界面。 */
  const [draftScope, setDraftScope] = useState<LayerDraftScope | undefined>(undefined);
  /** 界面名（导出文件名用；取 screen 时一并回填）。 */
  const [screenName, setScreenName] = useState<string>("");
  /** 草稿装载中（取 screen + open）：舞台蒙层提示，成功或失败即收。 */
  const [draftOpening, setDraftOpening] = useState(false);
  /**
   * 初始尺寸选择器（2026-11-29 用户定：初始界面不要空画布，先图形化选 UI 比例/尺寸）。
   * 出现判据 = 还没挑过尺寸（sizePicked=false）且没有真实文档装进来（draftLoaded=false）：
   * 占位界面 "default"（无草稿链路）恒满足；导入图片 / 已有版本的界面在草稿 open 成功后
   * draftLoaded 置真、选择器永不出现。draftOpening 期间也不显示（先让装载走完，别闪一下）。
   */
  const [sizePicked, setSizePicked] = useState(false);
  const [draftLoaded, setDraftLoaded] = useState(false);
  /**
   * 无草稿时界面变更（agent 定尺寸 / 出图落版本）→ screens SSE 重取界面（不轮询）。
   * reloadRef 标记「本次 effect 是事件触发的重取」：重取不再把装载态置真，免得选择器被卸载重挂、丢掉用户正在挑的尺寸。
   */
  const [screenReloadToken, setScreenReloadToken] = useState(0);
  const reloadRef = useRef(false);
  useServerEvents((ev) => {
    if (!realScreenId || draftLoaded || draftOpening) return;
    if (ev.scope === "screens" && ev.screenId === realScreenId) {
      reloadRef.current = true;
      setScreenReloadToken((t) => t + 1);
    }
  });
  /** agent 定下的画布尺寸（无版本时从 layoutJson 取），由下方 effect 应用到尺寸选择器的同一路径。 */
  const [agentCanvasSize, setAgentCanvasSize] = useState<{ w: number; h: number } | null>(null);
  useEffect(() => {
    if (!realScreenId || !canReadScreen) {
      setDraftScope(undefined);
      setDraftOpening(false);
      return;
    }
    let alive = true;
    // 事件重取不重置装载态（见 reloadRef）；首次进入界面才置装载中
    if (!reloadRef.current) setDraftOpening(true);
    reloadRef.current = false;
    setDraftScope(undefined);
    fetchScreen(realScreenId)
      .then((r) => {
        if (!alive) return;
        setScreenName(r.screen.name);
        const versionKey = r.screen.currentVersionId;
        if (!versionKey) {
          setDraftOpening(false);
          const size = agentCanvasSizeOf(r.screen.layoutJson);
          // agent 已定尺寸（或在出图）时不报「先导入图片」——那句话对这种界面是误导
          if (size) setAgentCanvasSize(size);
          else setNotice(msg().layerEditor.draft.noVersion);
          return;
        }
        setDraftOpening(true);
        setDraftScope({ screenId: realScreenId, versionKey });
      })
      .catch((err: unknown) => {
        if (!alive) return;
        setDraftOpening(false);
        setNotice(fmt(msg().layerEditor.draft.openFailed, { detail: errReason(err) }));
        clientLog("image.layerEditor", "draft screen fetch failed", { screenId: realScreenId, error: errReason(err) }); // i18n-exempt: 发给 clientLog 的日志文本
      });
    return () => {
      alive = false;
    };
  }, [realScreenId, screenReloadToken, canReadScreen]);
  /**
   * 用户参考线（PS Guides）：文档级对齐辅助（不进 LayerDoc——不是像素，导出合成天然不参与），
   * 经草稿 session 持久化与恢复（只读演示态下仅在浏览器内存生效）。
   */
  const [guides, setGuidesState] = useState<Guide[]>([]);
  const setGuides = useCallback((next: Guide[] | ((prev: Guide[]) => Guide[])) => {
    setGuidesState((prev) => (typeof next === "function" ? next(prev) : next));
  }, []);
  // 历史回写参考线（撤销/重做画布级条目）
  useEffect(() => {
    restoreGuidesRef.current = (g: Guide[]) => {
      setGuidesState(g);
    };
  }, []);
  /** 草稿文档装进编辑器后重新适应视窗的令牌（首开 / 切版本 / 丢弃重开各 +1）。 */
  const [draftFitToken, setDraftFitToken] = useState(0);
  const draftLife = useLayerDraftLifecycle({
    draftScope,
    readOnly: false,
    loop,
    session: { guides },
    resetSession: () => setGuides([]),
    onRestoreSession: (s) => setGuides(s.guides ?? []),
    setNotice,
    onLoaded: () => {
      setDraftOpening(false);
      setDraftLoaded(true);
      setDraftFitToken((t) => t + 1);
    },
    onOpenFailed: () => setDraftOpening(false),
  });
  /**
   * 草稿已装载后：界面当前版本变了（agent 出图落了新版本）→ 先排空待写入的草稿，再切到新版本的草稿。
   * 各版本草稿独立存在后端，旧版本的编辑不丢；版本身份没变则不动。
   */
  useServerEvents((ev) => {
    if (!realScreenId || !draftLoaded || ev.scope !== "screens" || ev.screenId !== realScreenId) return;
    void (async () => {
      let next: LayerDraftScope | null = null;
      try {
        const r = await fetchScreen(realScreenId);
        next = switchedDraftScope(draftScope, r.screen.currentVersionId);
      } catch (err) {
        clientLog("image.layerEditor", "screen version check failed", { screenId: realScreenId, error: errReason(err) }); // i18n-exempt: 发给 clientLog 的日志文本
        return;
      }
      if (!next) return;
      await draftLife.flush();
      setDraftScope(next);
    })();
  });
  /** 文字图层（H 包）：选项栏参数 + T 工具落层 + 属性面板改参重渲染（位图只有后端一处渲染）。 */
  const textLayer = useTextLayer({
    // 占位界面不是真界面：字体清单等按界面寻址的请求一律不发（同 uiSplit 插件的口径）
    screenId: realScreenId ?? undefined,
    doc,
    loop,
    loadPixelCanvas,
    setNotice,
    onPlaced: () => setTool("select"),
  });
  /**
   * 拆 UI 元素被点（画布框 / 浮窗列表 / 面板行）：选中面板行；图层按名字对应元素（图层名 = 元素名），
   * 同名层恰好一个则连带选中，没有或多于一个就不选（不猜）。
   */
  const pickUiSplitElement = useCallback(
    (elementId: string, elementName: string) => {
      setUiSplitSelected(elementId);
      const same = loop.docNow().layers.filter((x) => x.name === elementName);
      if (same.length === 1) select(same[0].id);
    },
    // eslint-disable-next-line react-hooks/exhaustive-deps
    [loop]
  );
  /** 蒙版红宝石覆盖层开关（PS 快速蒙版体验，快捷键 \）；缺省开启 */
  const [maskOverlay, setMaskOverlay] = useState(true);
  /** 选区「软边 / 换色」两个边缘处理开关（删除与剪切时用）。localStorage 常驻。 */
  const [wand] = useState<WandPrefs>(() => loadWandPrefs());
  /** 网格吸附（像素画用）：格距 + 起点偏移（像素画的网格不一定从 0,0 对齐），localStorage 常驻。 */
  const [grid, setGrid] = useState<PixelGrid>(() => loadGridPrefs());
  const updateGrid = useCallback((patch: Partial<PixelGrid>) => {
    setGrid((prev) => {
      const next = { ...prev, ...patch };
      saveGridPrefs(next);
      return next;
    });
  }, []);
  /** 标尺/参考线显隐（Ctrl+R / Ctrl+;）：localStorage 常驻（工具状态跨文档跟随用户，同网格口径）。 */
  const [rulerVisible, setRulerVisible] = useState(() => loadGuideViewPrefs().rulerVisible);
  const [guidesVisible, setGuidesVisible] = useState(() => loadGuideViewPrefs().guidesVisible);
  useEffect(() => {
    saveGuideViewPrefs({ rulerVisible, guidesVisible });
  }, [rulerVisible, guidesVisible]);
  /**
   * 平铺模式（无缝贴图预览）：画布按 3×3 重复拼接显示。
   * 选区/搬层与平铺预览的绕回语义冲突，平铺下被锁（routePointerDown 的 tileLock）。
   */
  const [tileMode, setTileMode] = useState(false);
  /** 正在编辑曲线的曲线层 id（null = 关着）；开着期间整段一个 doc 撤销（beginDocGesture 包住）。 */
  const [curveEditId, setCurveEditId] = useState<string | null>(null);
  /** 曲线编辑器底衬的直方图（打开时从选中曲线层下方合成像素算一次）。 */
  const [curveHist, setCurveHist] = useState<Uint32Array | null>(null);
  const fittedRef = useRef(false);

  // 首次量到舞台 → 适合窗口（只做一次，不覆盖用户之后的缩放）
  useEffect(() => {
    if (fittedRef.current || stage.w <= 0 || stage.h <= 0) return;
    fittedRef.current = true;
    setView(fitView(doc.canvas, stage));
  }, [stage, doc.canvas, setView]);

  // 草稿文档装进编辑器（首开 / 切版本 / 丢弃重开）后再适合一次：画布从占位换成真身，
  // 旧视窗可能对着空处。只随令牌触发，不抢用户之后的缩放。
  useEffect(() => {
    if (draftFitToken === 0 || stage.w <= 0 || stage.h <= 0) return;
    setView(fitView(loop.docNow().canvas, stage));
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [draftFitToken]);

  /* ===== 手势（视图手势 / 画布吸附 / 手势状态机 / 参考线手势）=====
     已整体搬入 useEditorGestures（刀④，docs/specs/2026-10-25-layer-editor-container-refactor.md
     §3.3）：滚轮缩放与空格 keyup、吸附换算（snapToCanvas/moveSnap/snapPointAll/guidePosOf）、
     onPointerDown 路由执行器、onPointerMove 分支链、finishGesture 收尾，以及 guideFeedback /
     guideCursor / snapGuides 视图态与 gesture ref，都由本 hook 持有并经返回值交回。
     按下路由的纯函数 `routePointerDown` 原地在 useEditorLoop.ts，pointerRouting.test.ts
     是它的安全网。 */
  const {
    onPointerDown,
    onPointerMove,
    onPointerUp,
    snapGuides,
    guideFeedback,
    guideCursor,
    cancelGesture,
  } = useEditorGestures({
    engine: { loop, stage, stageRef },
    toolState: { tool },
    grid,
    guides: { guides, setGuides, guidesVisible, rulerVisible },
    selection: { soft: softSelection },
    params: { tileMode, resample },
    text: { onTextPlace: textLayer.placeText },
    session: { spaceDown, setSpaceDown, setNotice },
  });

  /* ===== 编辑动作 ===== */

  const run = (err: string | null) => {
    if (err) setNotice(err);
    else setNotice(null);
  };

  /**
   * 复制：选区像素写进**系统剪贴板**（PNG，原尺寸、保留透明）。写入失败 = 复制失败，原因进提示条。
   * 唯一来源是系统剪贴板，不再有页面内剪贴板。
   */
  const doCopy = useCallback(async () => {
    const buf = loop.copySelection();
    if (typeof buf === "string") {
      setNotice(buf);
      return;
    }
    try {
      await writeToSystemClipboard(buf);
      setNotice(fmt(msg().layerEditor.editor.copied, { w: buf.width, h: buf.height }));
    } catch (err) {
      setNotice(fmt(msg().layerEditor.editor.copyFailed, { detail: errReason(err) }));
    }
  }, [loop]);

  /** 清除选区像素（菜单「清除」/ Delete / 浮动条「删除」/ 剪切的后半段共用）：失败原因进提示条。 */
  const doClear = useCallback(
    () => run(loop.deleteSelection({ feather: wand.softRing, defringe: wand.defringe })),
    [loop, wand.softRing, wand.defringe]
  );

  /** 剪切：先写系统剪贴板，**写入成功后才清除选区像素**；写入失败则选区原样保留。 */
  const doCut = useCallback(async () => {
    const buf = loop.copySelection();
    if (typeof buf === "string") {
      setNotice(buf);
      return;
    }
    try {
      await writeToSystemClipboard(buf);
    } catch (err) {
      setNotice(fmt(msg().layerEditor.editor.cutFailed, { detail: errReason(err) }));
      return;
    }
    doClear();
  }, [loop, doClear]);

  /**
   * 粘贴 = **把像素原样贴进画布**，与原选区无关、不做任何缩放。
   * 落点算法单源在 `image/layerPixels.pastePlacement`（原像素居中；比画布大就超出，不缩）。
   */
  const pastePlacementFor = useCallback(
    (w: number, h: number): Rect => pastePlacement({ w, h }, loop.docNow().canvas),
    [loop]
  );

  /** 图片 Blob → 原像素缓冲 → 新图层（落点 pastePlacement）。Ctrl+V 与菜单粘贴共用这一步。 */
  const pasteBlobAsLayer = useCallback(
    async (blob: Blob) => {
      try {
        const img = await blobToImage(blob);
        const canvas = createBuffer(img.naturalWidth, img.naturalHeight);
        const ctx = canvas.getContext("2d");
        if (!ctx) throw new Error(msg().layerEditor.editor.canvas2dCreateFailed);
        ctx.drawImage(img, 0, 0);
        loop.addLayerFromCanvas(canvas, pastePlacementFor(canvas.width, canvas.height), fmt(msg().layerEditor.editor.pasteLayerName, { n: loop.docNow().layers.length + 1 }));
        setNotice(fmt(msg().layerEditor.editor.pasteDone, { w: canvas.width, h: canvas.height }));
      } catch (err) {
        setNotice(fmt(msg().layerEditor.editor.pasteFailed, { detail: errReason(err) }));
      }
    },
    [loop, pastePlacementFor]
  );

  /**
   * 菜单「粘贴」入口（不经 Ctrl+V）：用 navigator.clipboard.read() 读系统剪贴板图片。
   * 读取失败（权限被拒等）把原因显示出来。Ctrl+V 走原生 paste 事件，见下方监听。
   */
  const doPaste = useCallback(async () => {
    let blob: Blob | null = null;
    try {
      const items = await navigator.clipboard.read();
      for (const item of items) {
        const type = item.types.find((t) => t.startsWith("image/"));
        if (type) {
          blob = await item.getType(type);
          break;
        }
      }
    } catch (err) {
      setNotice(fmt(msg().layerEditor.editor.clipboardReadFailed, { detail: errReason(err) }));
      return;
    }
    if (!blob) {
      setNotice(msg().layerEditor.editor.clipboardNoImage);
      return;
    }
    await pasteBlobAsLayer(blob);
  }, [pasteBlobAsLayer]);

  /* ===== 图层动作 ===== */

  // 显隐 / 锁定 / 蒙版开关是无损视图标记：不进撤销栈（撤销画笔不拨回它们），但要落草稿
  const toggleVisible = (id: string) =>
    loop.commitView((d) => updateLayer(d, id, { visible: !d.layers.find((l) => l.id === id)?.visible }));
  const toggleLock = (id: string) =>
    loop.commitView((d) => updateLayer(d, id, { locked: !d.layers.find((l) => l.id === id)?.locked }));
  const rename = (id: string, name: string) =>
    loop.commitDoc((d) => updateLayer(d, id, { name: name.slice(0, LAYER_EDITOR.layerNameMaxChars) }));
  const setOpacity = (id: string, v: number) => loop.commitDoc((d) => updateLayer(d, id, { opacity: v }));
  /** 翻转选中层（镜像，非旋转）：失败原因进状态栏 */
  const flipLayer = (axis: "h" | "v") => {
    const err = loop.flipLayer(axis);
    if (err) setNotice(err);
  };
  /** 挂蒙版：拒绝原因（如文字层）进提示条，不静默 */
  const addMask = (id: string) => {
    const err = loop.addMask(id);
    if (err) setNotice(err);
  };
  const duplicate = (id: string) => loop.commitDoc((d) => duplicateLayer(d, id, LAYER_EDITOR.duplicateOffsetPx));
  const remove = (id: string) => {
    // 锁定层不许删（准入单源：lockedRefusal）；拒绝原因进提示条
    const target = layerById(loop.docNow(), id);
    const refusal = target ? lockedRefusal(target, "delete") : null;
    if (refusal) {
      setNotice(refusal);
      return;
    }
    // 删层顺手退掉与它关联的编辑态（蒙版编辑/曲线编辑开着删层 = 编辑悬空）
    if (loop.maskEditId === id) loop.setMaskEditId(null);
    if (curveEditId === id) {
      setCurveEditId(null);
      setCurveHist(null);
      loop.endDocGesture();
    }
    loop.commitDoc((d) => removeLayer(d, id));
  };
  const order = (id: string, dir: number) => loop.commitDoc((d) => moveLayerOrder(d, id, dir));
  // 选层不进撤销栈：它是工作状态不是编辑（进了栈，Ctrl+Z 撤的就是"选层"而不是上一笔）
  const select = (id: string) => loop.applyDoc((d) => ({ ...d, selectedId: id }));
  /** 进入/退出某层的蒙版编辑态（图层面板与「编辑蒙版」命令共用）：进入时顺手选中该层——落墨按选中层解析，不选中也打不进去。 */
  const setMaskEdit = (id: string | null) => {
    if (id) select(id);
    loop.setMaskEditId(id);
  };

  /** 新建空白图层（栈顶、画布尺寸、透明）：像素缓冲同步注册一块空画布。 */
  const addBlankLayer = useCallback(() => {
    const d = loop.docNow();
    const { doc: after, id } = newBlankLayer(d);
    const nextBuffers = new Map(loop.buffers);
    nextBuffers.set(id, createBuffer(d.canvas.w, d.canvas.h));
    loop.commitStructural({ doc: after, buffers: nextBuffers });
  }, [loop]);

  /** 新建曲线调整图层（栈顶、恒等曲线）：没有像素缓冲，参数全在 doc 里。 */
  const addCurveLayer = useCallback(() => {
    const d = loop.docNow();
    const { doc: after } = newCurveLayer(d);
    loop.commitDoc(() => after);
  }, [loop]);

  /** 打开曲线编辑器：直方图 = 该曲线层**下方**可见像素层的合成亮度分布（曲线作用的对象）。 */
  const openCurveEditor = useCallback(
    (id: string) => {
      const d = loop.docNow();
      const idx = d.layers.findIndex((l) => l.id === id);
      if (idx < 0 || (d.layers[idx].kind ?? "pixel") !== "curve") return;
      const below = d.layers.slice(0, idx).filter((l) => l.visible && (l.kind ?? "pixel") === "pixel");
      const hist = new Uint32Array(256);
      if (below.length > 0) {
        const acc = createBuffer(d.canvas.w, d.canvas.h);
        const actx = acc.getContext("2d");
        if (actx) {
          actx.imageSmoothingEnabled = false;
          if (d.canvas.bg) {
            actx.fillStyle = d.canvas.bg;
            actx.fillRect(0, 0, acc.width, acc.height);
          }
          for (const l of below) {
            const buf = loop.buffers.get(l.id);
            if (!buf) continue;
            actx.globalAlpha = Math.min(1, Math.max(0, l.opacity));
            actx.drawImage(buf, l.x, l.y, l.w, l.h);
          }
          actx.globalAlpha = 1;
          const img = actx.getImageData(0, 0, acc.width, acc.height);
          for (let i = 0; i < img.data.length; i += 4) {
            hist[Math.round(0.299 * img.data[i] + 0.587 * img.data[i + 1] + 0.114 * img.data[i + 2])] += 1;
          }
        }
      }
      setCurveHist(hist);
      loop.beginDocGesture();
      setCurveEditId(id);
    },
    [loop]
  );

  /** 关曲线编辑器：整段拖点 = 一条 doc 撤销（endDocGesture 收口）。 */
  const closeCurveEditor = useCallback(() => {
    setCurveEditId(null);
    setCurveHist(null);
    loop.endDocGesture();
  }, [loop]);

  /**
   * 向下合并：上下两层各自先按**自己的**蒙版（生效才用，停用当没有）裁好、再按层不透明度叠进合并结果。
   * 画面合成复用 layerCompose.drawPixelLayer（与导出/画布预览同一段），合并后的像素 = 合并前所见。
   * 合并结果是一张普通像素层：两层蒙版烘焙进像素后即丢弃，不合并蒙版本身。
   * 一步撤销：commitStructural 的快照同时含文档、缓冲、蒙版表，撤销会把两层及各自蒙版（含启用状态）原样放回。
   */
  const mergeDown = useCallback(() => {
    const d = loop.docNow();
    const plan = mergeDownPlanOf(d);
    if (!plan) return;
    const top = d.layers.find((l) => l.id === plan.topId);
    const bottom = d.layers.find((l) => l.id === plan.bottomId);
    if (!top || !bottom) return;
    // 上层会被吃掉（等于删层），锁定的上层不许合并
    const refusal = lockedRefusal(top, "merge");
    if (refusal) {
      setNotice(refusal);
      return;
    }
    const sides = mergeDownSidesOf(top, bottom, loop.buffers, loop.masks, loop.loadErrors);
    if (!sides.ok) {
      setNotice(sides.reason);
      return;
    }
    // 合成结果 = 两层内容的外接矩形（下层先落、上层按不透明度叠上来）
    const x0 = Math.min(top.x, bottom.x);
    const y0 = Math.min(top.y, bottom.y);
    const x1 = Math.max(top.x + top.w, bottom.x + bottom.w);
    const y1 = Math.max(top.y + top.h, bottom.y + bottom.h);
    const merged = createBuffer(x1 - x0, y1 - y0);
    const mctx = merged.getContext("2d");
    if (!mctx) return;
    // 合并是烘焙动作：两层都按所选重采样模式落进像素（等大时自动走邻近）
    const { bottom: bSide, top: tSide } = sides;
    drawPixelLayer(
      mctx,
      bSide.buffer,
      bSide.mask,
      { x: bottom.x - x0, y: bottom.y - y0, w: bottom.w, h: bottom.h },
      bottom.opacity,
      modeForDraw(resample, bSide.buffer.width, bSide.buffer.height, bottom.w, bottom.h)
    );
    drawPixelLayer(
      mctx,
      tSide.buffer,
      tSide.mask,
      { x: top.x - x0, y: top.y - y0, w: top.w, h: top.h },
      top.opacity,
      modeForDraw(resample, tSide.buffer.width, tSide.buffer.height, top.w, top.h)
    );
    const nextBuffers = new Map(loop.buffers);
    nextBuffers.set(plan.bottomId, merged);
    nextBuffers.delete(plan.topId);
    // 两层的蒙版都已烘焙进像素：蒙版表里两层的条目都移除（下层的蒙版随 mergedBottomPatch 一并清空）
    const nextMasks = new Map(loop.masks);
    nextMasks.delete(plan.topId);
    nextMasks.delete(plan.bottomId);
    // 上层隐藏的内容不合（visible=false 的层按 PS 口径整层丢弃；锁定层照常合）
    loop.commitStructural({
      doc: mergeDownDoc(
        d,
        plan,
        mergedBottomPatch({ x: x0, y: y0, w: x1 - x0, h: y1 - y0 }, merged.width, merged.height)
      ),
      buffers: nextBuffers,
      masks: nextMasks,
    });
  }, [loop, resample]);

  /**
   * 画布大小（PS「画布大小」）：改边长 + 按锚点整体平移图层，**不重采样**，一条文档撤销。
   * 先收掉进行中的浮动块（它的落点是画布坐标，移位后会错位），再清选区（同理）。
   * 参考线随内容平移（不进撤销栈，见 canvasSize.shiftGuides）。
   */
  const applyCanvasSize = useCallback(
    (w: number, h: number, anchor: CanvasAnchor) => {
      if (loop.float) loop.commitFloat(resample);
      loop.setSelection(null);
      const d = loop.docNow();
      const { dx, dy } = canvasResizeOffset(d.canvas, w, h, anchor);
      loop.commitStructural({
        doc: { ...resizeCanvasDoc(d, w, h, anchor), resizeTrack: trackCanvasResize(d, dx, dy) },
        guidesBefore: guides,
        guidesAfter: shiftGuides(guides, dx, dy, w, h),
      });
      setSizeDialog(null);
      setNotice(fmt(msg().layerEditor.editor.canvasResized, { w, h }));
    },
    [loop, resample, guides]
  );

  /** 初始尺寸选择（CanvasPresetPicker）：复用上面的画布大小路径（居中锚点、不重采样），选中即进正常编辑态。 */
  const applyInitialCanvasSize = useCallback(
    (w: number, h: number) => {
      applyCanvasSize(w, h, DEFAULT_CANVAS_ANCHOR);
      setSizePicked(true);
      fittedRef.current = false; // 下一次量到舞台时重新适合窗口（占位正方形 → 真实宽高比）
    },
    [applyCanvasSize]
  );
  /**
   * 后端定的画布尺寸（agent 或人定的，SSE 重取回灌）：还没有草稿时以它为准，用完即清。
   * 这是后端状态回灌，不是用户操作：经 applyDoc 直写文档、不进撤销栈、不报提示；尺寸没变整段不动。
   */
  useEffect(() => {
    if (!agentCanvasSize) return;
    setAgentCanvasSize(null);
    if (draftLoaded) return;
    setSizePicked(true);
    const synced = syncedCanvasDoc(loop.docNow(), agentCanvasSize, guides);
    if (!synced) return;
    loop.applyDoc(() => synced.doc);
    setGuides(synced.guides);
    fittedRef.current = false;
  }, [agentCanvasSize, draftLoaded, loop, guides, setGuides]);
  /** 人在选择器里点尺寸：真实界面还没图时写回后端（与 agent 定尺寸同一入口），agent 才看得到；占位界面只改本地。 */
  const pickInitialCanvasSize = useCallback(
    (w: number, h: number) => {
      applyInitialCanvasSize(w, h);
      if (!realScreenId || draftLoaded) return;
      saveScreenCanvasSize(realScreenId, w, h).catch((err: unknown) => {
        setNotice(fmt(msg().layerEditor.canvasPicker.saveFailed, { detail: errReason(err) }));
        clientLog("image.layerEditor", "canvas size save failed", { screenId: realScreenId, w, h, error: errReason(err) }); // i18n-exempt: 发给 clientLog 的日志文本
      });
    },
    [applyInitialCanvasSize, realScreenId, draftLoaded]
  );

  /**
   * 图像大小（PS「图像大小」）：画布 + 全部图层等比缩放，像素按所选模式烘焙进新缓冲。
   * 同样先收浮动块、清选区；烘焙失败（有层像素未载入）只报错、不改动任何东西。
   */
  const applyImageSize = useCallback(
    (w: number, h: number, mode: ResampleMode) => {
      if (loop.float) loop.commitFloat(resample);
      loop.setSelection(null);
      const d = loop.docNow();
      const baked = bakeImageDoc(d, loop.buffers, loop.masks, w, h, mode);
      setSizeDialog(null);
      if (!baked.ok) {
        setNotice(baked.error);
        return;
      }
      loop.commitStructural({
        doc: { ...baked.doc, resizeTrack: trackImageResize(d, baked.doc.canvas.w, baked.doc.canvas.h, mode) },
        buffers: baked.buffers,
        masks: baked.masks,
        guidesBefore: guides,
        guidesAfter: scaleGuides(guides, d.canvas.w, d.canvas.h, w, h),
      });
      setNotice(fmt(msg().layerEditor.editor.imageResized, { w, h, label: mode }));
    },
    [loop, resample, guides]
  );

  /** AI 智能移除与拆图动作控制器（拆出自上帝组件） */
  const removeSplit = useRemoveSplitAction({
    doc,
    loop,
    screenId,
    loadPixelCanvas,
    setNotice,
  });

  /** 拆层表单外扩预览：随拆层框显隐（showUiSplitBoxes）联动隐藏，与弹窗预览同一套 expandCropBox / 颜色标签。 */
  const uiSplitExpandPreview = useMemo(
    () => uiSplitExpandPreviewOf(uiSplit.job, uiSplitExpand, showUiSplitBoxes),
    [uiSplit.job, uiSplitExpand, showUiSplitBoxes]
  );

  /** AI 局部编辑动作控制器（涂蒙版 + 提示词 → 局部重绘，结果原地替换图层） */
  const inpaint = useInpaintAction({
    doc,
    loop,
    screenId,
    loadPixelCanvas,
    setNotice,
  });

  /** AI 扩图动作控制器（画布透明区 → 本地外补画板工作流补内容，结果替换底图）。
   *  与「画布大小」（几何扩容）是两条独立动作：先拉画布、再补内容。 */
  const aiOutpaint = useAiOutpaintAction({
    loop,
    screenId,
    resample,
    loadPixelCanvas,
    setNotice,
  });

  /** 局部编辑模型按 editor_inpaint 任务角色解析（不兜底）；providers 未加载时 promptOptional 取保守值 false */
  const [providers, setProviders] = useState<ProvidersResponse | null>(() => peekProvidersCache());
  useEffect(() => {
    let alive = true;
    fetchProviders()
      .then((r) => {
        if (alive) setProviders(r);
      })
      .catch((err: unknown) => {
        clientLog("image.layerEditor", "providers load failed", { error: String(err) });
      });
    return () => {
      alive = false;
    };
  }, []);
  const inpaintModel = useMemo(() => resolvedTaskModel(providers, "editor_inpaint"), [providers]);

  /** 智能图层：以原生高清分辨率导出透明 PNG */
  const handleExportSmartLayer = useCallback(async (layerId: string) => {
    const layer = doc.layers.find((l) => l.id === layerId);
    if (!layer) return;
    const fileName = `${layer.name || "smart-layer"}_highres.png`;
    const buf = loop.buffers.get(layerId);
    if (buf) {
      const blob = await new Promise<Blob | null>((resolve) => buf.toBlob(resolve, "image/png"));
      if (blob) {
        const url = URL.createObjectURL(blob);
        const a = document.createElement("a");
        a.href = url;
        a.download = fileName;
        document.body.appendChild(a);
        a.click();
        a.remove();
        setTimeout(() => URL.revokeObjectURL(url), 1000);
        return;
      }
    }
    const targetUrl = layer.sourceUrl || layer.url;
    if (targetUrl) {
      const a = document.createElement("a");
      a.href = targetUrl;
      a.download = fileName;
      document.body.appendChild(a);
      a.click();
      a.remove();
    }
  }, [doc, loop]);

  /* ===== 导出工程 / 下载素材包（顶栏两个按钮，业务在 handleExportAssetPackage / handleExportProjectFile） ===== */

  /**
   * 导出素材包（zip：PSD + 每层独立 PNG + index.json 清单）。
   *
   * PSD 在**前端**生成（每层像素只在编辑器缓冲里，后端看不到当前这版层，见 image/psdExport.ts 头注释），
   * 随请求上传给后端；后端出逐层 PNG 与清单，打成同一个 zip 返回——一次下载拿到美术用的 PSD
   * 和引擎用的 PNG + 位置清单。PSD 生成失败（缺像素层）不算整包失败：如实提示，只出 PNG + 清单。
   */
  const handleExportAssetPackage = useCallback(async () => {
    if (!draftScope) {
      setNotice(msg().layerEditor.draft.noVersion);
      return;
    }
    let psd: { bytes: Uint8Array; fileName: string } | undefined;
    let psdFailure: string | null = null;
    try {
      // ag-psd 体积大，只在导出时按需加载（独立 chunk），不进首屏包
      const { buildNodeFromBuffers, encodePsd, verifyPsdBytes } = await import("../../image/psdExport");
      const node = buildNodeFromBuffers(doc, loop.buffers, loop.masks);
      const bytes = encodePsd(node);
      verifyPsdBytes(bytes, {
        width: node.width,
        height: node.height,
        layerNames: node.layers.map((l) => l.name),
      });
      psd = { bytes, fileName: psdFileNameOf(screenName || screenId) };
    } catch (err: unknown) {
      psdFailure = errReason(err);
      clientLog("image.layerEditor", "asset package psd skipped", { screenId, error: psdFailure }); // i18n-exempt
    }
    try {
      const { fileName, blob } = await downloadAssetPackage(draftScope.screenId, draftScope.versionKey, psd);
      const url = URL.createObjectURL(blob);
      const a = document.createElement("a");
      a.href = url;
      a.download = fileName;
      document.body.appendChild(a);
      a.click();
      a.remove();
      setTimeout(() => URL.revokeObjectURL(url), 1000);
      setNotice(psdFailure === null
        ? fmt(msg().misc.image.assetPackageExported, { name: fileName })
        : fmt(msg().misc.image.assetPackageExportedNoPsd, { name: fileName, reason: psdFailure }));
      clientLog("image.layerEditor", "asset package exported", { // i18n-exempt
        screenId: draftScope.screenId, versionKey: draftScope.versionKey, bytes: blob.size, psd: psd !== undefined,
      });
    } catch (err: unknown) {
      const detail = errReason(err);
      setNotice(fmt(msg().misc.image.assetPackageExportFailed, { reason: detail }));
      clientLog("image.layerEditor", "asset package export failed", { screenId: draftScope?.screenId, error: detail }); // i18n-exempt
    }
  }, [draftScope, doc, loop, screenId, screenName]);

  /** 导出工程文件（后端打包 zip：清单 + 图层文档 + 全部资产）。 */
  const handleExportProjectFile = useCallback(async () => {
    if (!draftScope) {
      setNotice(msg().layerEditor.draft.noVersion);
      return;
    }
    try {
      const { fileName, blob } = await downloadProjectFile(draftScope.screenId, draftScope.versionKey);
      const url = URL.createObjectURL(blob);
      const a = document.createElement("a");
      a.href = url;
      a.download = fileName;
      document.body.appendChild(a);
      a.click();
      a.remove();
      setTimeout(() => URL.revokeObjectURL(url), 1000);
      setNotice(fmt(msg().misc.image.projectFileExported, { name: fileName }));
      clientLog("image.layerEditor", "project file exported", { screenId: draftScope.screenId, versionKey: draftScope.versionKey, bytes: blob.size }); // i18n-exempt
    } catch (err: unknown) {
      const detail = errReason(err);
      setNotice(fmt(msg().misc.image.projectFileExportFailed, { reason: detail }));
      clientLog("image.layerEditor", "project file export failed", { screenId: draftScope?.screenId, error: detail }); // i18n-exempt
    }
  }, [draftScope]);

  /** 智能图层：栅格化为普通图层（固化为当前画布尺寸） */
  const handleRasterizeSmartLayer = useCallback((layerId: string) => {
    const layer = doc.layers.find((l) => l.id === layerId);
    if (!layer || layer.kind !== "smart") return;
    const oldBuf = loop.buffers.get(layerId);
    const tw = Math.max(1, Math.round(layer.w));
    const th = Math.max(1, Math.round(layer.h));
    const nextBuffers = new Map(loop.buffers);
    if (oldBuf) {
      const newBuf = createBuffer(tw, th);
      const ctx = newBuf.getContext("2d");
      if (ctx) {
        drawResampled(
          ctx,
          oldBuf,
          0,
          0,
          oldBuf.width,
          oldBuf.height,
          0,
          0,
          tw,
          th,
          modeForDraw(resample, oldBuf.width, oldBuf.height, tw, th)
        );
        nextBuffers.set(layerId, newBuf);
      }
    }
    // 蒙版与位图必须同尺寸（蒙版缓冲 = 层缓冲尺寸），位图重采样到 (tw, th) 时蒙版跟着走；蒙版是 alpha 口径，用平滑插值
    const nextMasks = new Map(loop.masks);
    const oldMask = loop.masks.get(layerId);
    if (oldMask) {
      const newMask = createBuffer(tw, th);
      const mctx = newMask.getContext("2d");
      if (!mctx) {
        setNotice(msg().layerEditor.editor.rasterizeCanvasFail);
        return;
      }
      drawResampled(mctx, oldMask, 0, 0, oldMask.width, oldMask.height, 0, 0, tw, th, "bilinear");
      nextMasks.set(layerId, newMask);
    }
    loop.commitStructural({ doc: rasterizeSmartLayerDoc(loop.docNow(), layerId), buffers: nextBuffers, masks: nextMasks });
    setNotice(fmt(msg().layerEditor.editor.rasterized, { name: layer.name }));
  }, [doc, loop, resample]);

  /** 文字图层：栅格化为普通像素层（保留当前渲染位图与层矩形，丢掉文字属性——位图不再跟随属性变）。 */
  const handleRasterizeTextLayer = useCallback(
    (layerId: string) => {
      const layer = doc.layers.find((l) => l.id === layerId);
      if (!layer || layer.kind !== "text") return;
      // 缓冲就是渲染位图（装载时按 url 拉的），直接沿用；矩形按缓冲实际尺寸收齐。
      const buf = loop.buffers.get(layerId);
      const w = buf?.width ?? Math.max(1, Math.round(layer.w));
      const h = buf?.height ?? Math.max(1, Math.round(layer.h));
      loop.commitStructural({
        doc: updateLayer(loop.docNow(), layerId, {
          kind: "pixel",
          text: undefined,
          srcW: w,
          srcH: h,
          w,
          h,
          edited: true,
        }),
      });
      setNotice(fmt(msg().layerEditor.editor.rasterizedPixel, { name: layer.name }));
    },
    [doc, loop]
  );

  /* ===== 命令注册（菜单 / 快捷键 / 右端按钮同一份登记；业务函数仍在上面，插件只登记位置与可用条件） ===== */

  const [menuOpen, setMenuOpen] = useState(false);
  /** 图层面板里有手势进行中 / 右键菜单开着：编辑器快捷键让路（与菜单展开同口径）。 */
  const [panelBusy, setPanelBusy] = useState(false);
  /** 工具栏的备选模式列表开着：同样让快捷键让路（Esc 只收列表） */
  const [toolFlyoutOpen, setToolFlyoutOpen] = useState(false);
  const busy = removeSplit.loading || inpaint.loading;

  /**
   * Ctrl+V 粘贴：监听浏览器原生 paste 事件，从 clipboardData 取图片（见 pasteImage.ts）。
   * Ctrl+V 的 keydown 不被编辑器 preventDefault，浏览器才会派发这个事件。
   * 同时开着多个编辑器时只由栈顶（最后挂载、仍开着）的那个处理，不贴两次。
   * 菜单/对话框/面板手势进行中时编辑器不响应键盘（与 useEditorKeyboard 同口径），粘贴也让路。
   * 回调与状态经 ref 读取最新值，监听本身只在挂载/卸载时注册一次。
   */
  const pasteBlobRef = useRef(pasteBlobAsLayer);
  pasteBlobRef.current = pasteBlobAsLayer;
  const busyRef = useRef(busy);
  busyRef.current = busy;
  const keysBlockedRef = useRef(false);
  keysBlockedRef.current = sizeDialog !== null || menuOpen || panelBusy || toolFlyoutOpen;
  useEffect(() => {
    const token = {};
    claimPasteOwner(token);
    const onPaste = (e: ClipboardEvent) => {
      if (!isTopPasteOwner(token)) return;
      if (keysBlockedRef.current) return;
      let decision: PasteDecision;
      try {
        decision = decidePaste(e.clipboardData, e.target);
      } catch (err) {
        e.preventDefault();
        setNotice(fmt(msg().layerEditor.editor.pasteFailed, { detail: errReason(err) }));
        return;
      }
      if (decision.kind === "skip") return; // 焦点在输入框：文字照常粘贴
      e.preventDefault();
      if (decision.kind === "none") {
        setNotice(msg().layerEditor.editor.clipboardNoImage);
        return;
      }
      if (busyRef.current) {
        setNotice(msg().layerEditor.editor.busyPaste);
        return;
      }
      void pasteBlobRef.current(decision.file);
    };
    window.addEventListener("paste", onPaste);
    return () => {
      window.removeEventListener("paste", onPaste);
      releasePasteOwner(token);
    };
  }, []);
  /** 「底色 → 自定义…」命令触发的隐藏取色器 */
  const canvasBgInputRef = useRef<HTMLInputElement>(null);
  const selectedLayer = layerById(doc, doc.selectedId);
  const canMergeDown = !!mergeDownPlanOf(doc);
  const setCanvasBg = (bg: string | null) => loop.commitDoc((d) => ({ ...d, canvas: { ...d.canvas, bg } }));
  const fitWindow = () => setView(fitView(doc.canvas, stage));
  const setZoom = (zoom: number) => setView((v) => ({ ...v, zoom }));

  /** 点工具栏图标 / Ctrl+T：切到该工具上次用的模式。 */
  const pickGroup = (group: ToolGroup) => setTool(modeForGroup(group, lastModes) as EditorTool);

  // split 模式默认打开（行为，不是界面装饰）：选定带版面的界面即自动开工（ui_split_start 幂等，
  // 已有运行中作业时后端原样返回）。每界面只尝试一次（失败如缺版本不重试，避免打后端）；启动后
  // 作业经 SSE 回源进面板。无后端/无版本 = 面板空（UiSplitPanel 对 null 作业渲染 null），如实呈现。
  const autoStartAttemptedRef = useRef<string | null>(null);
  useEffect(() => {
    // 只有界面有版本（draftScope 由 currentVersionId 决定）才开工：无版本 = 没有可拆的图，开工必然被拒
    if (!realScreenId || !draftScope || uiSplit.job || uiSplit.starting) return;
    if (autoStartAttemptedRef.current === realScreenId) return;
    autoStartAttemptedRef.current = realScreenId;
    void uiSplit.start().catch((err: unknown) => {
      const detail = String((err as { message?: unknown })?.message ?? err);
      // 自动开工失败（典型：界面还没有版本）不打扰界面，留痕即可；用户经 agent/重进界面再试
      clientLog("image.layerEditor", "ui-split auto start failed", { error: detail, screenId: realScreenId }); // i18n-exempt
    });
  }, [realScreenId, uiSplit, draftScope]);

  // Agent 切换视图（右栏 tabs「Agent/面板」）：**不持久化**——每次进编辑器都从缺省视图开始。
  // 缺省 = Agent 对话（2026-11-29 用户定：产品是 agent 驱动，打开先见对话，工具面板是辅助）；
  // 「窗口 → Agent 对话」命令与 tabs 同源。
  const agentAvailable = useAgentConversationAvailable();
  const [agentView, setAgentView] = useState(true);
  const switchAgentView = setAgentView;

  const { commands, panels, overlays } = mergeContributions([
    useFilePlugin({
      failedLayerCount: loop.failedLayers.size,
      smartLayerId: selectedLayer?.kind === "smart" ? selectedLayer.id : null,
      exportSmartLayer: (id) => void handleExportSmartLayer(id),
      // 两条导出命令常驻顶栏按钮，缺条件时置灰并在 hint 里说清怎么补（不 hidden——用户会以为没这功能）。
      exportProjectFile: () => void handleExportProjectFile(),
      exportAssetPackage: () => void handleExportAssetPackage(),
      hasScreen: realScreenId !== null,
      hasDraft: draftScope !== undefined,
      retryFailedLayers: loop.retryFailedLayers,
    }),
    useEditPlugin({
      canUndo: loop.canUndo,
      canRedo: loop.canRedo,
      undo: loop.undo,
      redo: loop.redo,
      undoLabel: loop.undoLabel,
      redoLabel: loop.redoLabel,
      copy: doCopy,
      cut: doCut,
      paste: doPaste,
      busy,
      clear: doClear,
      flipLayer,
    }),
    useSelectPlugin({
      selection: loop.selection,
      canvas: doc.canvas,
      selectAll: loop.selectAll,
      deselect: () => loop.setSelection(null),
      setSelectionMask: loop.setSelectionMask,
    }),
    useImagePlugin({
      canvasBg: doc.canvas.bg,
      openImageSize: () => setSizeDialog("image"),
      openCanvasSize: () => setSizeDialog("canvas"),
      tightenCanvas: () => loop.commitDoc((d) => tightenCanvas(d)),
      openAiOutpaint: aiOutpaint.openModal,
      setCanvasBg,
      pickCustomBg: () => canvasBgInputRef.current?.click(),
    }),
    useLayerPlugin({
      layer: selectedLayer,
      maskEditId: loop.maskEditId,
      busy,
      canMergeDown,
      addBlankLayer,
      addCurveLayer,
      duplicate,
      remove,
      mergeDown,
      moveOrder: order,
      toggleVisible,
      toggleLock,
      addMask,
      removeMask: loop.removeMask,
      toggleMaskEnabled: (id) => loop.commitView((d) => toggleMaskEnabled(d, id)),
      setMaskEdit,
      editCurve: openCurveEditor,
      rasterizeSmartLayer: handleRasterizeSmartLayer,
      textProps: { fonts: textLayer.fonts, onPatch: textLayer.patchText },
      rasterizeTextLayer: handleRasterizeTextLayer,
      panelData: {
        doc,
        buffers: loop.buffers,
        masks: loop.masks,
        loadErrors: loop.loadErrors,
        pixelVersion: loop.pixelVersion,
        onRetryLoad: loop.retryFailedLayers,
        onSelect: select,
        onRename: rename,
        onOpacity: setOpacity,
        docEdit: {
          view: loop.commitView,
          commit: loop.commitDoc,
        },
        onInteractionChange: setPanelBusy,
        pendingCandidates: uiSplitCandidates,
        showPending: showUiSplitCandidates,
        onTogglePending: () => setShowUiSplitCandidates((v) => !v),
        // 作业进行中才给审批（已停止的作业后端也会拒）
        onReviewPending: uiSplitRunning
          ? (action, c) => (c.taskId ? uiSplit.applyTask(c.taskId) : uiSplit.review(action, c.elementId, c.seq))
          : undefined,
      },
    }),
    useViewPlugin({
      zoomSteps: ZOOM_STEPS,
      zoom: view.zoom,
      fitWindow,
      setZoom,
      rulerVisible,
      setRulerVisible,
      guidesVisible,
      setGuidesVisible,
      hasGuides: guides.length > 0,
      clearGuides: () => setGuides([]),
      gridEnabled: grid.enabled,
      setGridEnabled: (enabled) => updateGrid({ enabled }),
      tileMode,
      setTileMode,
      isMaskEditing: !!loop.maskEditId,
      maskOverlay,
      setMaskOverlay,
    }),
    useAiPlugin({
      hasMaskOnSelected: !!selectedLayer?.hasMask,
      openRemoveSplit: () => removeSplit.openModal(),
      openInpaint: () => inpaint.openModal(),
    }),
    useMossBoxesPlugin({ state: moss, enabled: realScreenId !== null }),
    useUiSplitPlugin({
      // 占位值 "default" = 没选定界面：插件整体不登记（无空状态——自动开工让作业开出来即有内容）
      screenId: screenId === "default" ? undefined : screenId,
      job: uiSplit.job,
      running: uiSplitRunning,
      showBoxes: showUiSplitBoxes,
      stop: () => void uiSplit.stop(),
      selectedElementId: uiSplitSelected,
      onPickElement: pickUiSplitElement,
      candidates: uiSplitCandidates,
      showCandidates: showUiSplitCandidates,
      moveBox: uiSplit.moveBox,
      record: loop.recordEntry,
    }),
    // Agent 对话（App 层同一个 Provider 的视图）：右栏切换视图之一（坞顶 tabs 切换，
    // 开着独占整坞，缺省 Agent 优先）——不是并列分栏（2026-11-28 用户终审）
    agentContribution({ available: agentAvailable, visible: agentView, setVisible: switchAgentView }),
    // 文本框最后登记：手柄压在拆 UI 元素框之上，点手柄不会被元素框截走
    useTextBoxPlugin({ layer: selectedLayer, patchText: textLayer.patchText }),
  ]);

  const menus = buildMenus(commands);

  /**
   * 初始尺寸选择器出现条件（见上方 sizePicked / draftLoaded 的声明）：
   * 还没挑尺寸 + 没有真实文档 + 不在装载中。占位界面 "default" 恒显示；
   * 导入已有图 / 已有版本的界面在草稿 open 后 draftLoaded 置真，选择器不再出现。
   */
  const showSizePicker = !sizePicked && !draftLoaded && !draftOpening;

  /**
   * 键盘处理器（window 捕获阶段 keydown + keyup/blur 三监听）在 `useEditorKeyboard`
   * （docs/specs/2026-10-25-layer-editor-container-refactor.md §3.3）。命令型快捷键经上面的命令注册表统一分发，
   * 处理器里只剩 Esc/Enter 级联、工具字母键这类状态机型按键（editorKeyboard.test.ts 是安全网）。
   */
  useEditorKeyboard({
    engine: { loop },
    toolState: { tool, setTool, lastModes, setSpaceDown },
    grid: { grid },
    session: { cancelGesture },
    drafts: { curveEditId, setCurveEditId, setCurveHist },
    shell: { setNotice, sizeDialog, resample, commands, menuOpen: menuOpen || panelBusy || toolFlyoutOpen },
  });

  const selInfo = useMemo(() => {
    const s = loop.selection;
    if (!s) return msg().layerEditor.editor.noSelection;
    const b = selectionBoundsOf(s);
    if (!b) return msg().layerEditor.editor.selEmpty;
    // 掩码选区（椭圆选框 / 加减选）统一叫「不规则」，尺寸是它的外接框
    const tag = s.kind === "mask" ? msg().layerEditor.editor.selMask : "";
    return fmt(msg().layerEditor.editor.selInfo, { tag, w: Math.round(b.w), h: Math.round(b.h), x: Math.round(b.x), y: Math.round(b.y) });
  }, [loop.selection]);

  return createPortal(
    <div className="layer-editor">
      {/* 「图像 → 底色 → 自定义…」命令的取色器（隐藏触发件；命令只负责点开它） */}
      <input
        ref={canvasBgInputRef}
        type="color"
        style={{ display: "none" }}
        value={doc.canvas.bg ?? "#ffffff"}
        onChange={(e) => setCanvasBg(e.target.value)}
      />
      <header className="le-head" style={{ display: "flex", flexDirection: "column", height: "auto", padding: 0 }}>
        <MenuBar
          menus={menus}
          onOpenChange={setMenuOpen}
          center={
            realScreenId && !draftOpening && generation.kind === "failed" ? (
              <GenerationStatusBanner state={generation} />
            ) : undefined
          }
          right={
            <>
              {topbarExtras}
              {/* 导出两钮：与菜单同源（同一份命令登记），不可用时置灰、hint 说清缺什么 */}
              <CommandButton command={requireCommand(commands, "file.exportAssetPackage")} className="le-head-export" />
              <CommandButton command={requireCommand(commands, "file.exportProjectFile")} className="le-head-export" />
              {onOpenSettings && (
                <button
                  type="button"
                  className="le-head-settings"
                  title={msg().app.settings}
                  onClick={onOpenSettings}
                >
                  {msg().app.settings}
                </button>
              )}
            </>
          }
        />
        <EditorOptionsBar
          tool={tool}
          onPickMode={(mode) => setTool(mode as EditorTool)}
          soft={softSelection}
          onChangeSoft={setSoftSelection}
          grid={grid}
          onUpdateGrid={updateGrid}
          text={
            tool === "text"
              ? {
                  options: textLayer.options,
                  fonts: textLayer.fonts,
                  onPatch: (patch) => textLayer.setOptions((prev) => ({ ...prev, ...patch })),
                }
              : undefined
          }
          overlays={{
            moss: { visible: moss.showBoxes, onToggle: () => moss.setShowBoxes(!moss.showBoxes) },
            ...(hasUiSplitJob
              ? {
                  split: { visible: showUiSplitBoxes, onToggle: () => setShowUiSplitBoxes(!showUiSplitBoxes) },
                  candidates: {
                    visible: showUiSplitCandidates,
                    onToggle: () => setShowUiSplitCandidates((v) => !v),
                  },
                }
              : {}),
          }}
        />
      </header>

      <div className="le-body">
        {/* 左列 = 图标工具栏。工具参数只在选项栏。 */}
        <div className="le-left">
          <ToolGroupRail
            groups={TOOL_GROUPS}
            activeMode={tool}
            onPickGroup={pickGroup}
            onPickMode={(mode) => setTool(mode as EditorTool)}
            onFlyoutChange={setToolFlyoutOpen}
          />
        </div>
        <div className="le-stage-wrap">
        {showSizePicker && (
          <CanvasPresetPicker
            onPick={pickInitialCanvasSize}
            onLoadDemo={onLoadDemo}
            loadingDemo={loadingProject}
          />
        )}
        {(() => {
          const imageLayers = doc.layers.filter((l) => Boolean(l.url));
          const loadedImages = imageLayers.filter((l) => loop.buffers.has(l.id) || loop.loadErrors.has(l.id)).length;
          const layersLoading = draftLoaded && imageLayers.length > 0 && loadedImages < imageLayers.length;
          if (!syncing && !loadingProject && !draftOpening && !layersLoading) {
            return <GenerationStageOverlay state={generation} rulerVisible={rulerVisible} />;
          }
          const pct = !syncing && layersLoading ? Math.round((loadedImages / imageLayers.length) * 100) : null;
          return (
            <div className="le-stage-loading" role="status" aria-live="polite">
              <div className="le-stage-loading-card">
                <div className="le-stage-spinner" aria-hidden="true" />
                <div className="le-stage-loading-text">
                  {syncing
                    ? msg().app.syncingStatus
                    : layersLoading
                      ? fmt(m.canvasPicker.loadingLayers, { loaded: loadedImages, total: imageLayers.length })
                      : m.canvasPicker.loadingProject}
                </div>
                {pct !== null && (
                  <div className="le-stage-loading-bar">
                    <div className="le-stage-loading-fill" style={{ width: `${pct}%` }} />
                  </div>
                )}
              </div>
            </div>
          );
        })()}
        <LayerStage
          doc={doc}
          view={view}
          stage={stage}
          buffers={loop.buffers}
          masks={loop.masks}
          maskEditId={loop.maskEditId}
          maskOverlay={maskOverlay}
          loadErrors={loop.loadErrors}
          layerGizmo={null}
          resample={resample}
          pixelVersion={loop.pixelVersion}
          selection={loop.selection}
          float={loop.float}
          marquee={loop.marquee}
          snapGuides={snapGuides}
          tool={tool}
          tileMode={tileMode}
          marqueeShape={tool === "ellipse" ? "ellipse" : "rect"}
          // 蒙版外扩预览：只在移除拆图弹窗开着且后端支持外扩时非 null（hook 内已按开关把关）
          // 弹窗开着时弹窗预览优先；否则显示拆层表单外扩预览（表单收起时为 null）
          cropPreview={removeSplit.cropPreview ?? uiSplitExpandPreview}
          overlays={overlays}
          // 网格线（通用 aid）：吸附开着就画，任何工具下都可见——开关在左列网格块。
          grid={grid.enabled ? grid : null}
          // 用户参考线 + 标尺条（PS 口径）：线随草稿持久，标尺/显隐是视图开关
          guides={guides}
          showGuides={guidesVisible}
          rulerVisible={rulerVisible}
          guideFeedback={guideFeedback}
          cursorStyle={guideCursor}
          innerRef={stageRef}
          onPointerDown={onPointerDown}
          onPointerMove={onPointerMove}
          onPointerUp={onPointerUp}
        />
        {/* 导航器：右上角常驻整图缩略图 + 视口框，点/拖即平移视图；可收起 */}
        <Navigator
          doc={doc}
          view={view}
          stage={stage}
          buffers={loop.buffers}
          masks={loop.masks}
          pixelVersion={loop.pixelVersion}
          rulerVisible={rulerVisible}
          onCenterTo={(x, y) => setView((v) => ({ ...v, cx: x, cy: y }))}
        />
        {/* 拆 UI 浮窗：舞台左下角，**常驻**（2026-11-28「图2 UI 常驻」）——无作业时喂全零作业视图，
            真 UiSplitPanel 的完整控件骨架照常显示（0/0 空表）；真作业一到整体替换其数据。
            可收起展开（不进右侧面板坞，不设只读门禁） */}
        <UiSplitFloatWindow
          job={uiSplit.job ?? EMPTY_UI_SPLIT_JOB_VIEW}
          // 常驻态与图2 同构（进行中 · 全控件）：无真作业时 running 取 true 纯属展示位，
          // 停止/批量/切片的后端动作都已防无作业空转（onStop 判空、批量空表不可提交）
          running={uiSplit.job ? uiSplitRunning : true}
          selectedElementId={uiSplitSelected}
          onSelectElement={pickUiSplitElement}
          onStop={() => {
            if (uiSplit.job) void uiSplit.stop();
          }}
          onExtract={uiSplit.extract}
          onExtractBatch={uiSplit.extractBatch}
          onExpandChange={setUiSplitExpand}
          onAdoptAttempt={uiSplitRunning ? (elementId, seq) => uiSplit.review("approve", elementId, seq) : undefined}
          onRemoveAndRebuildText={uiSplitRunning ? uiSplit.removeAndRebuildText : undefined}
          onRebuildText={uiSplitRunning ? uiSplit.rebuildText : undefined}
          textPropsOf={(_id, name) => doc.layers.find((l) => l.kind === "text" && l.name === name)?.text ?? null}
        />
        <ContextualTaskBar
          hasSelection={!!loop.selection}
          hasMask={!!selectedLayer?.hasMask}
          isMaskEditing={!!loop.maskEditId}
          maskOverlay={maskOverlay}
          onToggleMaskOverlay={() => setMaskOverlay((v) => !v)}
          onOpenAiRemoveSplit={() => removeSplit.openModal()}
          onOpenAiInpaint={() => inpaint.openModal()}
          onInvertSelection={() => requireCommand(commands, "select.invert").run()}
          onDeselect={() => loop.setSelection(null)}
          onCopy={doCopy}
          onCut={doCut}
          onDelete={doClear}
        />
        {removeSplit.loading && (
          <div className="le-ai-overlay" role="status" aria-live="polite">
            <div className="le-ai-spinner" />
            <div className="le-ai-msg">{m.editor.aiRemoving}</div>
          </div>
        )}
        {inpaint.loading && (
          <div className="le-ai-overlay" role="status" aria-live="polite">
            <div className="le-ai-spinner" />
            <div className="le-ai-msg">{m.editor.aiInpainting}</div>
          </div>
        )}
        {draftOpening && (
          <div className="le-ai-overlay" role="status" aria-live="polite">
            <div className="le-ai-spinner" />
            <div className="le-ai-msg">{m.draft.opening}</div>
          </div>
        )}
        </div>
        {/* 右栏：视图切换 tabs（Agent/面板）+ 面板坞。Agent 开着时坞里只有对话；tabs 常驻在坞顶，随时切回。 */}
        <div className="le-dock-col">
          {agentAvailable && (
            <div className="le-viewtabs" role="tablist">
              <button
                type="button"
                role="tab"
                aria-selected={agentView}
                className={`le-viewtab${agentView ? " active" : ""}`}
                onClick={() => switchAgentView(true)}
              >
                Agent
              </button>
              <button
                type="button"
                role="tab"
                aria-selected={!agentView}
                className={`le-viewtab${!agentView ? " active" : ""}`}
                onClick={() => switchAgentView(false)}
              >
                {m.panelDock.panelsTab}
              </button>
            </div>
          )}
          <PanelDock panels={panels} commands={commands} />
        </div>
      </div>

      {/* 底栏 = 状态 + 缩放控件（缩放是控件不是说明文字：给足按钮样式与当前档位读数） */}
      <footer className="le-foot">
        <span className="le-status-size" title={m.editor.outputSize}>
          {doc.canvas.w}×{doc.canvas.h}
        </span>
        <span className="le-status">
          {uiSplitRunning && uiSplit.job && (
            <b className="le-status-float" title={m.editor.uiSplitRunningTitle}>
              {m.editor.uiSplitRunning} · {uiSplit.job.counts.done}/{uiSplit.job.counts.total}
            </b>
          )}
          {loop.float ? <b className="le-status-float">{m.editor.floating}</b> : selInfo}
          {loop.float && m.editor.floatHint}
          {loop.maskEditId && <b className="le-status-mask">{m.editor.maskEditing}</b>}
        </span>
        {notice && <span className="le-notice">{notice}</span>}
        <div className="le-zoom" role="group" aria-label={m.editor.zoom}>
          <span className="le-zoom-title">{m.editor.zoom}</span>
          {ZOOM_STEPS.map((z) => (
            <button
              key={z}
              type="button"
              className={Math.abs(view.zoom - z) < 0.001 ? "on" : ""}
              title={fmt(m.plugins.view.zoomTo, { pct: Math.round(z * 100) })}
              onClick={() => setZoom(z)}
            >
              {Math.round(z * 100)}%
            </button>
          ))}
          <button type="button" title={m.plugins.view.fitHint} onClick={fitWindow}>
            {m.plugins.view.fit}
          </button>
          <button type="button" title={m.plugins.view.actualSizeHint} onClick={() => setZoom(1)}>
            {m.plugins.view.actualSize}
          </button>
          <span className="le-zoom-now" title={m.editor.currentZoom}>
            {Math.round(view.zoom * 100)}%
          </span>
          <button
            type="button"
            className="le-help"
            title={helpText()}
          >
            ?
          </button>
        </div>
      </footer>

      {/* 曲线编辑器（曲线调整图层）：拖点实时预览，完成/关闭收一条 doc 撤销 */}
      {curveEditId &&
        (() => {
          const layer = layerById(doc, curveEditId);
          if (!layer || (layer.kind ?? "pixel") !== "curve") return null;
          return (
            <CurveEditorModal
              title={fmt(m.editor.curveTitle, { name: layer.name })}
              points={layer.curvePoints ?? []}
              histogram={curveHist}
              onPreview={(pts) => loop.applyDoc((d) => updateLayer(d, curveEditId, { curvePoints: pts }))}
              onDone={closeCurveEditor}
            />
          );
        })()}
      {sizeDialog === "canvas" && (
        <CanvasSizeDialog
          current={{ w: doc.canvas.w, h: doc.canvas.h }}
          onApply={applyCanvasSize}
          onClose={() => setSizeDialog(null)}
        />
      )}
      {sizeDialog === "image" && (
        <ImageSizeDialog
          current={{ w: doc.canvas.w, h: doc.canvas.h }}
          defaultMode={resample}
          onApply={applyImageSize}
          onClose={() => setSizeDialog(null)}
        />
      )}
      <AiRemoveSplitModal
        open={removeSplit.modalOpen}
        layerName={removeSplit.targetLayer?.name}
        maskBbox={removeSplit.maskBbox}
        loading={removeSplit.loading}
        cropExpandRange={removeSplit.cropExpandRange}
        removeCropExpand={removeSplit.removeExpand}
        onRemoveCropExpandChange={removeSplit.setRemoveExpand}
        cutoutCropExpand={removeSplit.cutoutExpand}
        onCutoutCropExpandChange={removeSplit.setCutoutExpand}
        removeCropSize={removeSplit.removeCropSize}
        cutoutCropSize={removeSplit.cutoutCropSize}
        onClose={removeSplit.closeModal}
        onSubmit={removeSplit.executeRemoveSplit}
      />
      <AiInpaintModal
        open={inpaint.modalOpen}
        layerName={inpaint.targetLayer?.name}
        maskBbox={inpaint.maskBbox}
        loading={inpaint.loading}
        promptOptional={inpaintModel?.model.capabilities.promptOptional === true}
        modelMissing={providers !== null && inpaintModel === null}
        onClose={inpaint.closeModal}
        onSubmit={inpaint.executeInpaint}
      />
      {/* AI 扩图（与上面 AI 局部编辑并列的两个独立能力）：
          扩图吃「画布里的透明区域」而不是蒙版——先「画布大小」拉出范围，再这里补内容。 */}
      <AiOutpaintModal
        open={aiOutpaint.open}
        nodeTitle={screenId}
        canvasSize={{ w: doc.canvas.w, h: doc.canvas.h }}
        pads={aiOutpaint.open ? measureOutpaintPads(composeDocCanvas(doc, loop.buffers, loop.masks)) : null}
        loading={aiOutpaint.loading}
        onClose={aiOutpaint.closeModal}
        onSubmit={aiOutpaint.execute}
      />
    </div>,
    document.body
  );
}


/**
 * 把复制像素写进系统剪贴板（PNG），让它跨页面刷新、跨窗口、贴进别的应用都能用。
 * 不支持或失败都抛错，由调用方（doCopy / doCut）显示到提示条——不在这里静默返回。
 */
async function writeToSystemClipboard(canvas: HTMLCanvasElement): Promise<void> {
  if (typeof ClipboardItem === "undefined") throw new Error(msg().layerEditor.editor.noClipboardItem);
  if (!navigator.clipboard?.write) throw new Error(msg().layerEditor.editor.noClipboardWrite);
  // PNG 以 Promise 形式交给 ClipboardItem：写入请求在 Ctrl+C 的用户手势内同步发起，编码完成后再落盘。
  const png = new Promise<Blob>((resolve, reject) =>
    canvas.toBlob((blob) => (blob ? resolve(blob) : reject(new Error(msg().layerEditor.editor.pngEncodeFailed))), "image/png")
  );
  await navigator.clipboard.write([new ClipboardItem({ "image/png": png })]);
}

/** 错误原因文本（非 Error 也要能显示，不吞）。 */
function errReason(err: unknown): string {
  return err instanceof Error ? err.message : String(err);
}

function blobToImage(blob: Blob): Promise<HTMLImageElement> {
  return new Promise((resolve, reject) => {
    const url = URL.createObjectURL(blob);
    const el = new Image();
    el.onload = () => {
      URL.revokeObjectURL(url);
      resolve(el);
    };
    el.onerror = () => {
      URL.revokeObjectURL(url);
      reject(new Error(msg().layerEditor.editor.imageDecodeFailed));
    };
    el.src = url;
  });
}

