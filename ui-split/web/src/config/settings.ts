/**
 * 仓库根 settings.json 加载器（数值真相源 = /settings.json）。
 * 本文件禁止写死几何数字；改尺寸只改 JSON。
 */
import type { NodeType } from "../types";
import settingsJson from "@repo-root/settings.json";

export interface NodeHandleSettings {
  sizePx: number;
  borderPx: number;
  plusFontPx: number;
  centerOutsetPx: number;
  hitPadPx: number;
}

/** 图片标注编辑器画布内常量（分层位图范式，spec 2026-07-23-image-annotation-layer）。纯 JS 用，不进 CSS 变量。 */
export interface AnnotationSettings {
  brushDefaultSizePx: number;
  brushMinPx: number;
  brushMaxPx: number;
  defaultColor: string;
  textDefaultSizePx: number;
  rectDefaultLineWidthPx: number;
  presetColors: string[];
}

/** 节点下方提示词卡：短提示词保持紧凑，长提示词自动加宽加高（JS 算宽高）。 */
export interface PromptCardSettings {
  minWidthPx: number;
  maxWidthPx: number;
  /** 提示词框高度下限（行）；随内容动态撑高。 */
  minLines: number;
  /** 提示词框高度上限（行）；超过后框内滚动。 */
  maxLines: number;
  /** 图片生成卡固定宽度；内容长度只改变提示词高度，底栏在卡内换行。 */
  imageWidthPx: number;
  /** 超过此字符数开始按字加宽 */
  expandAtChars: number;
  widthPerExtraCharPx: number;
  /** 单行超过此字符数开始按行长加宽 */
  expandAtLineChars: number;
  widthPerLineCharPx: number;
  /**
   * 底栏（.gp-footer）动作行宽度上限：底栏是 nowrap 弹性行、控件随模型 capabilities 增减，
   * 其自然宽会回灌卡片宽度（usePromptBoxFit 的 fitWidthPx）——不封顶时按钮/控件越多卡片越宽。
   * 超过本值由 JS 封顶交给底栏自身压缩（控件 min-width 归零 + overflow 兜底）。
   * 刻意小于 maxWidthPx：长提示词仍可把卡片加宽到 maxWidthPx，但那是文字需要，不是动作行需要。
   */
  actionMaxWidthPx: number;
}

/** 生成卡参考 chip：缩略图边长 + 指代名字号 + 删除钮（JS/CSS 共用）。 */
export interface RefChipSettings {
  sizePx: number;
  labelFontPx: number;
  xBtnSizePx: number;
}

/** 图片节点「纯色图」：长边像素 + 默认色 + 预设色板（纯 JS，不进 CSS）。 */
export interface SolidColorSettings {
  longSidePx: number;
  defaultColor: string;
  presetColors: string[];
}

/** 图片裁剪/扩图编辑器：最小裁切边长 + 手柄命中/绘制尺寸 + 边缘吸附 + 扩图上限（JS/CSS 共用）。 */
export interface CropSettings {
  minSizePx: number;
  handleSizePx: number;
  /** 吸附网格步长（对齐生图模型友好档位，8 的倍数）。 */
  snapStepPx: number;
  /** 吸附触发容差（屏幕像素，按显示缩放换算到图像空间）。 */
  snapScreenPx: number;
  /** 扩图后画布单边上限（px）。 */
  expandMaxSidePx: number;
  /** 扩图视图在选框外预留的图像空间边距（给手柄留拖拽余量）。 */
  expandViewMarginPx: number;
  /** 扩图背景色预设（透明是独立选项，不在此列）。 */
  expandBgPresetColors: string[];
}

/**
 * 面板坞几何（图层编辑器右侧）：主坞默认/上下限宽、侧坞（属性列，主坞左邻）默认/上下限宽、
 * 收起窄条宽、拖拽条宽；JS 与 CSS 共用。两列收起后都是同一个窄条宽。
 */
export interface PanelDockSettings {
  defaultWidthPx: number;
  minWidthPx: number;
  maxWidthPx: number;
  /** 侧坞默认宽（px）。 */
  sideDefaultWidthPx: number;
  /** 侧坞最小宽（px）。 */
  sideMinWidthPx: number;
  /** 侧坞最大宽（px）。 */
  sideMaxWidthPx: number;
  /** 整坞收起后的窄条宽度（CSS 消费）。 */
  collapsedWidthPx: number;
  /** 左边缘拖拽条的命中宽度（CSS 消费）。 */
  resizeHandlePx: number;
}

/** 图层编辑器（简易 PS）：舞台留白 / 手柄 / 最小层尺寸 / 画布上限 / 图层缩略边长；JS 与 CSS 共用。 */
export interface LayerEditorSettings {
  /** 右侧面板坞几何。 */
  panelDock: PanelDockSettings;
  /** 画布在舞台里的留白（屏幕像素，适合窗口时用）。 */
  stagePaddingPx: number;
  /** 图层变换框的手柄绘制/命中边长（屏幕像素）。 */
  handleSizePx: number;
  /** 图层最小边长（画布像素）。 */
  minLayerSizePx: number;
  /** 画布最小边长（防止拖成 0 尺寸画布）。 */
  minCanvasSidePx: number;
  /** 画布单边上限（防误拖出超大画布把导出撑爆）。 */
  maxCanvasSidePx: number;
  /** 图层名长度上限。 */
  layerNameMaxChars: number;
  /** 复制图层的默认偏移（画布像素）。 */
  duplicateOffsetPx: number;
  /** 缩放档位按钮。 */
  zoomSteps: number[];
  /** 新建文档的画布边长（无上游底图时）。 */
  newCanvasSidePx: number;
  /** 初始画布尺寸选择器的分辨率档位（比例与档位解耦，见 CanvasPresetPicker）。 */
  canvasPicker: CanvasPickerSettings;
  /** 图层面板缩略图边长（屏幕像素）。 */
  layerRowThumbPx: number;
  /** 图层面板单行固定行高（屏幕像素）：拖动排序 / 眼睛拖扫按它把指针 Y 换算成行号。 */
  layerRowHeightPx: number;
  /** 图层行最左眼睛列的宽度（屏幕像素）。 */
  layerEyeColPx: number;
  /** 图层行按住拖动超过多少屏幕像素才算开始排序（低于它仍是点击）。 */
  layerSortThresholdPx: number;
  /**
   * 吸附容差（**屏幕像素**；按当前视图缩放换算到画布空间）。
   * 与裁剪同口径：容差按屏幕算，放大后吸附手感不变。
   */
  snapScreenPx: number;
  /** 画布底色预设（透明是独立选项，不在此列）。 */
  canvasBgPresetColors: string[];
  /** 铅笔最小笔刷边长（画布像素）。 */
  pencilMinPx: number;
  /** 铅笔最大笔刷边长（画布像素）。 */
  pencilMaxPx: number;
  /** 铅笔默认笔刷边长（画布像素）。 */
  pencilDefaultPx: number;
  /** 画笔/橡皮最小直径（画布像素）。 */
  paintMinPx: number;
  /** 画笔/橡皮最大直径（画布像素；圆刷可以比方铅笔大得多）。 */
  paintMaxPx: number;
  /** 画笔/橡皮默认直径（画布像素）。 */
  paintDefaultPx: number;
  /** 调色板色格上限（超出后加新色挤掉最旧的）。 */
  paletteMaxSwatches: number;
  /** 标尺条宽度（屏幕像素；上/左两条等宽，PS 标尺口径）。 */
  rulerSizePx: number;
  /** 参考线命中半径（屏幕像素；指针离线多近算"抓住它"）。 */
  guideHitPx: number;
  /** 标尺主刻度最小屏幕间距（按缩放自适应取 1-2-5 档位）。 */
  rulerTickMinPx: number;
  /** 导航器缩略图的长边上限（屏幕像素）；画布等比装进这个见方盒子。 */
  navigatorThumbMaxPx: number;
  /** 导航器缩略图重绘节流（毫秒）：笔画中像素版本每帧都变，合成不能逐帧跟。 */
  navigatorRefreshMs: number;
  /** 拆 UI 元素框叠加层与面板的几何（JS/CSS 共用，规约 §13）。 */
  uiSplit: UiSplitOverlaySettings;
  /** 文字图层文本框叠加层几何（手柄绘制/命中边长、拖框最小边长；画布像素）。 */
  textBox: TextBoxOverlaySettings;
}

/** 分辨率档位 id（同时是 i18n `canvasPicker.tiers` 的标签键）。 */
export type ResolutionTierId = "720p" | "1080p" | "2K" | "4K";

/** 初始画布尺寸选择器：分辨率档位按短边定，长边随比例算；默认档位。 */
export interface CanvasPickerSettings {
  defaultTierId: ResolutionTierId;
  resolutionTiers: { id: ResolutionTierId; shortPx: number }[];
}

/** 文字图层文本框叠加层几何。 */
export interface TextBoxOverlaySettings {
  /** 文本框手柄边长（屏幕像素）。 */
  handleSizePx: number;
  /** 拖动文本框手柄后的最小边长（画布像素）。 */
  minSizePx: number;
}

/** 拆 UI 元素框叠加层几何。 */
export interface UiSplitOverlaySettings {
  /** 元素框线宽（画布像素；<1 按 hairline 画）。 */
  boxStrokePx: number;
  /** 框角标签字号（屏幕像素）。 */
  boxLabelFontPx: number;
  /** 框角标签内边距（屏幕像素）。 */
  boxLabelPadPx: number;
  /** 拆 UI 浮窗宽度（屏幕像素）。 */
  floatWidthPx: number;
  /** 拆 UI 浮窗展开时的最大高度（视口高度百分比，超出框内滚动）。 */
  floatMaxHeightVh: number;
  /** 面板一行左侧缩略图边长（参照裁片 / 抠图结果各一个）。 */
  rowThumbPx: number;
  /** 展开详情四格的单格边长（固定像素，四格 + 间距刚好装进浮窗宽）。 */
  detailCellPx: number;
  /** 抠图结果缩略图请求宽度（/api/gen 的 w 参数，缩略档位）。 */
  cutoutFetchPx: number;
  /** 阶段条圆形图标直径。 */
  stageIconPx: number;
  /** 顶栏圆环进度直径（SVG 视窗 36 单位）。 */
  progressRingPx: number;
  /** 行右侧状态圆标直径。 */
  stateBadgePx: number;
  /** 尝试小圆点直径。 */
  attemptDotPx: number;
  /** 展开详情里尝试小方块边长。 */
  attemptChipPx: number;
  /** 选中元素框的缩放手柄边长（屏幕像素）。 */
  handleSizePx: number;
  /** 拖动元素框缩放手柄后的最小边长（原图像素）。 */
  minSizePx: number;
}

/** 剪辑台时间线几何（轨高 / 面板高 / filmstrip 格宽 / 预览帧率）；JS 与 CSS 共用。 */
export interface ComposeTimelineSettings {
  panelHeightPx: number;
  videoTrackHeightPx: number;
  audioTrackHeightPx: number;
  overlayTrackHeightPx: number;
  filmstripTileWidthPx: number;
  /** 方向键逐帧步进用帧率（与成片默认 fps 对齐）。 */
  previewFps: number;
}

/** 序列帧条几何：单帧选择（重抠/精修）用，JS 与 CSS 共用同一组数字。 */
export interface SequenceFrameStripSettings {
  thumbWidthPx: number;
  thumbHeightPx: number;
  gapPx: number;
  /** 帧条高度上限（超出出横向滚动条）。 */
  maxHeightPx: number;
}

/**
 * 画布滚轮缩放。
 * 缩放上限与缩略图 LOD 解耦：调整预览档位不能顺带改变用户可达到的画布倍率。
 */
export interface CameraZoomSettings {
  min: number;
  max: number;
}

/** 主壳三栏宽度（左文件树 / 右 Agent）；画布占剩余。Agent 栏可拖拽调宽（min/max 夹取）。 */
export interface ShellLayoutSettings {
  treePaneWidthPx: number;
  agentPaneWidthPx: number;
  agentPaneMinWidthPx: number;
  agentPaneMaxWidthPx: number;
}

/** 小地图：面板宽高 + 节点高度估值（节点高度内容自适应，bbox 用统一估值）。纯 JS 用（宽高走 inline style）。 */
export interface MinimapSettings {
  widthPx: number;
  heightPx: number;
  nodeHeightEstimatePx: number;
}

/** 自用临时图床（temp-r2-host）：R2 免费额度 + 预警阈值比例。纯 JS 用。 */
export interface TempHostSettings {
  quotaBytes: number;
  warnRatio: number;
}

/** 宫格容器：格子短边 / 间距 / 新建默认行列（上次选择另记 session）。 */
export interface GridContainerSettings {
  cellShortPx: number;
  gapPx: number;
  defaultCols: number;
  defaultRows: number;
  /** 槽位相对宫格节点原点的 X inset（对齐 .node-body padding） */
  slotInsetXPx: number;
  /** 槽位相对宫格节点原点的 Y inset（对齐 .node-head + body padding） */
  slotInsetYPx: number;
  /** image 卡相对 media 框多出的纵向 chrome（标题行+内边距），槽位步距按此加高，防叠卡 */
  cardChromeYPx: number;
}

/**
 * text 节点卡面排版常量（JS/CSS/C# 三端共用）：app.css 的 .text-node 规则经 applyUiCssVars 注入的变量消费；
 * 后端 AgentToolHelpers.EstimateTextCardHeight 按同一份常量把正文折行估高（单源 = 本 JSON，禁止在别处写死同义数字）。
 */
export interface TextNodeSettings {
  fontSizePx: number;
  lineHeight: number;
  contentPaddingXPx: number;
  contentPaddingYPx: number;
  contentBorderPx: number;
  contentMinHeightPx: number;
  bodyPaddingPx: number;
  surfaceBorderPx: number;
  /** 折行估宽系数：CJK/全角字符 em 宽 */
  cjkCharEm: number;
  /** 折行估宽系数：ASCII 半角字符 em 宽 */
  asciiCharEm: number;
  /** 估算高度安全系数（≥1）：排版避宁可偏大，防低估重叠 */
  heightSafetyFactor: number;
}

export interface UiSettings {
  nodeHandle: NodeHandleSettings;
  mediaFrameShortPx: number;
  nodeMinWidth: Record<NodeType, number>;
  promptCard: PromptCardSettings;
  refChip: RefChipSettings;
  annotation: AnnotationSettings;
  solidColor: SolidColorSettings;
  crop: CropSettings;
  /** 图层编辑器几何（layerEditor 模态）。 */
  layerEditor: LayerEditorSettings;
  composeTimeline: ComposeTimelineSettings;
  gridContainer: GridContainerSettings;
  textNode: TextNodeSettings;
  /** 非 text 类型节点无实测/存档时的卡面高度兜底常量（后端估高用，前端不消费）。 */
  nodeEstimateHeightPx: Partial<Record<NodeType, number>>;
  /** Audio Split 切片列表默认可视高度上限（切片多时出滚动条；JS/CSS 共用）。 */
  audioSplitList: AudioSplitListSettings;
  /** 视频提取音频弹层几何（波形/标尺/手柄/吸附，纯 JS canvas 用）。 */
  audioExtract: AudioExtractSettings;
  thumbnailLevels: number[];
  /** 序列帧条几何（单帧选择用；缩略尺寸/间距/高度上限，JS 与 CSS 共用）。 */
  sequenceFrameStrip: SequenceFrameStripSettings;
  viewportMarginPx: number;
  minimap: MinimapSettings;
  /** 连线 SVG 动态 bbox 的外扩边距（世界坐标 px，纯 JS）。 */
  wireBBoxMarginPx: number;
  /** 缩到该 zoom 以下跳过已连边的计算/绘制/标记/命中（临时拖线保留）；放大跨回即恢复。 */
  wireCullZoom: number;
  /** 视口外连线不挂 DOM 的外扩边距（屏幕 px，按 zoom 折进世界坐标）：线在视口边缘不突然消失/闪现，须大于 viewportMarginPx。 */
  wireCullMarginPx: number;
  /** 连线裁剪视口矩形的量化格（屏幕 px，按 zoom 折进世界坐标）：矩形只在跨格时变值，平移帧间可见集合不重算。 */
  wireCullCellPx: number;
  cameraZoom: CameraZoomSettings;
  shell: ShellLayoutSettings;
  tempHost: TempHostSettings;
  /** 3D 导演台视口几何（scene3d-node 消费）。 */
  scene3d: Scene3dSettings;
}

/** Audio Split 切片列表：默认可视高度上限（约 8 行切片；拖拽调高存档后不设限）。JS/CSS 共用。 */
export interface AudioSplitListSettings {
  maxHeightPx: number;
}

/** 提取音频弹层（AudioExtractModal）：波形/标尺高、手柄命中宽、静音吸附半径、最短区间。纯 JS 用（canvas 自绘）。 */
export interface AudioExtractSettings {
  waveformHeightPx: number;
  rulerHeightPx: number;
  handleGrabPx: number;
  snapRadiusMs: number;
  minRangeMs: number;
}

export const SETTINGS: UiSettings = settingsJson as UiSettings;

/** 3D 导演台视口几何（纯 JS 消费：three.js 场景/相机/吸附；不进 CSS 变量）。 */
export interface Scene3dSettings {
  /** 入口卡缺省高度（用户可拖高，存档 NodeState.height）；实时视口在全屏编辑器内撑满。 */
  viewportHeightPx: number;
  /** 入口截图（最近一帧）最长边钳宽（px）：控制 data URL 落库体积。 */
  previewMaxWidthPx: number;
  /** 机位出图（静帧入库）的输出短边（px）：静帧没有逐帧编码成本，比成片基准（720）高一档。 */
  stillShortEdgePx: number;
  /** 地面网格边长（米）与分割数（每格 = extent/divisions 米）。 */
  gridExtentM: number;
  gridDivisions: number;
  /** 新增方块缺省尺寸（米）。 */
  defaultBoxM: { w: number; h: number; d: number };
  /** 视口相机初始距离/高度（米）。 */
  cameraDistanceM: number;
  cameraHeightM: number;
  /** 相机远裁剪面（米）：编辑视口与取景器共用，同时决定成片导出能看多远。
   *  必须大于 fogFarM——否则远处物体在雾把它化入背景之前就被硬切，露出一条突兀的边界。 */
  cameraFarM: number;
  /** 场景雾（米）：fogNearM 起雾、fogFarM 完全化入背景色（纵深线索）。
   *  按场景尺度定，不是按人眼距离——道路/街区这类上百米的场景要能看见远处，雾必须比场景更远。 */
  fogNearM: number;
  fogFarM: number;
  /** 新增物体级联落点的网格步长（米）；gizmo 交互本身连续无吸附。 */
  moveSnapM: number;
  /** 人偶选中关节的标记球半径（米）。 */
  jointMarkerM: number;
  /** 人偶点选命中的骨骼贴射线半径（米；蒙皮 raycast 不可靠，点选按骨骼点距离判定）。 */
  jointHitRadiusM: number;
  /** 摄影机视锥线框长度（米，自由视口中显示取景范围）。 */
  frustumLengthM: number;
  /** 摄影机注视点节点（look-at node）小球半径（米）。 */
  aimNodeM: number;
  /** 摄影机机身的拾取球半径（米）：看不见，只放大可点范围。 */
  camPickRadiusM: number;
  /** 选中摄影机时的取景预览小窗：最大宽/高（px，按该机位画幅等比放进这个框）与距视口边的留白（px）。 */
  camPreviewMaxWPx: number;
  camPreviewMaxHPx: number;
  camPreviewMarginPx: number;
  /** 轨迹关键帧控制点球半径（米）。 */
  camPathDotM: number;
  /** 动画面板（时间轴+属性）展开高度（px）；JS/CSS 共用。 */
  animPanelHeightPx: number;
  /** 时间轴轨道行高（px）；JS/CSS 共用。 */
  trackRowHeightPx: number;
  /** 时间轴关键帧菱形手柄半径（px）；JS/CSS 共用。 */
  keyframeHandlePx: number;
}

export const SCENE3D = SETTINGS.scene3d;

export const NODE_HANDLE = SETTINGS.nodeHandle;
export const MEDIA_FRAME_SHORT = SETTINGS.mediaFrameShortPx;
export const NODE_MIN_WIDTH = SETTINGS.nodeMinWidth;
export const PROMPT_CARD = SETTINGS.promptCard;
export const REF_CHIP = SETTINGS.refChip;
export const ANNOTATION = SETTINGS.annotation;
export const SOLID_COLOR = SETTINGS.solidColor;
export const CROP = SETTINGS.crop;
export const LAYER_EDITOR = SETTINGS.layerEditor;
export const PANEL_DOCK = SETTINGS.layerEditor.panelDock;
export const COMPOSE_TIMELINE = SETTINGS.composeTimeline;
export const GRID_CONTAINER = SETTINGS.gridContainer;
export const TEXT_NODE = SETTINGS.textNode;
export const AUDIO_SPLIT_LIST = SETTINGS.audioSplitList;
export const AUDIO_EXTRACT = SETTINGS.audioExtract;
export const THUMBNAIL_LEVELS = SETTINGS.thumbnailLevels;
export const SEQUENCE_FRAME_STRIP = SETTINGS.sequenceFrameStrip;
export const VIEWPORT_MARGIN_PX = SETTINGS.viewportMarginPx;
export const MINIMAP = SETTINGS.minimap;
export const WIRE_BBOX_MARGIN_PX = SETTINGS.wireBBoxMarginPx;
export const WIRE_CULL_ZOOM = SETTINGS.wireCullZoom;
export const WIRE_CULL_MARGIN_PX = SETTINGS.wireCullMarginPx;
export const WIRE_CULL_CELL_PX = SETTINGS.wireCullCellPx;
export const SHELL = SETTINGS.shell;
export const TEMP_HOST = SETTINGS.tempHost;
export const CAMERA_ZOOM_MIN = SETTINGS.cameraZoom.min;
export const CAMERA_ZOOM_MAX = SETTINGS.cameraZoom.max;

/** 夹到 settings.cameraZoom 合法区间（滚轮 / 会话恢复共用）。 */
export function clampCameraZoom(z: number): number {
  return Math.min(CAMERA_ZOOM_MAX, Math.max(CAMERA_ZOOM_MIN, z));
}

/** 夹到 settings.shell 的 Agent 栏宽合法区间（拖拽手柄 / 会话恢复共用）。 */
export function clampAgentPaneWidth(w: number): number {
  return Math.min(SHELL.agentPaneMaxWidthPx, Math.max(SHELL.agentPaneMinWidthPx, w));
}

/** 把 settings 里的手柄几何注入 CSS 变量。须在首屏渲染前调用一次。 */
export function applyUiCssVars(root: HTMLElement = document.documentElement): void {
  const h = NODE_HANDLE;
  root.style.setProperty("--node-handle-size", `${h.sizePx}px`);
  root.style.setProperty("--node-handle-border", `${h.borderPx}px`);
  root.style.setProperty("--node-handle-plus-fs", `${h.plusFontPx}px`);
  root.style.setProperty("--node-handle-center-outset", `${h.centerOutsetPx}px`);
  root.style.setProperty("--node-handle-hit-pad", `${h.hitPadPx}px`);
  const p = PROMPT_CARD;
  root.style.setProperty("--prompt-card-min-width", `${p.minWidthPx}px`);
  root.style.setProperty("--prompt-card-max-width", `${p.maxWidthPx}px`);
  const r = REF_CHIP;
  root.style.setProperty("--ref-chip-size", `${r.sizePx}px`);
  root.style.setProperty("--ref-chip-label-fs", `${r.labelFontPx}px`);
  root.style.setProperty("--ref-chip-x-size", `${r.xBtnSizePx}px`);
  const ct = COMPOSE_TIMELINE;
  root.style.setProperty("--ce-tl-panel-h", `${ct.panelHeightPx}px`);
  root.style.setProperty("--ce-track-video-h", `${ct.videoTrackHeightPx}px`);
  root.style.setProperty("--ce-track-audio-h", `${ct.audioTrackHeightPx}px`);
  root.style.setProperty("--ce-track-overlay-h", `${ct.overlayTrackHeightPx}px`);
  root.style.setProperty("--crop-handle-size", `${CROP.handleSizePx}px`);
  root.style.setProperty("--le-handle-size", `${LAYER_EDITOR.handleSizePx}px`);
  root.style.setProperty("--le-row-thumb", `${LAYER_EDITOR.layerRowThumbPx}px`);
  root.style.setProperty("--le-row-h", `${LAYER_EDITOR.layerRowHeightPx}px`);
  root.style.setProperty("--le-eye-col", `${LAYER_EDITOR.layerEyeColPx}px`);
  root.style.setProperty("--le-ruler-size", `${LAYER_EDITOR.rulerSizePx}px`);
  root.style.setProperty("--le-dock-collapsed-w", `${PANEL_DOCK.collapsedWidthPx}px`);
  root.style.setProperty("--le-dock-handle", `${PANEL_DOCK.resizeHandlePx}px`);
  root.style.setProperty("--grid-cell", `${GRID_CONTAINER.cellShortPx}px`);
  root.style.setProperty("--shell-tree-w", `${SHELL.treePaneWidthPx}px`);
  root.style.setProperty("--shell-agent-w", `${SHELL.agentPaneWidthPx}px`);
  for (const [type, px] of Object.entries(NODE_MIN_WIDTH)) {
    root.style.setProperty(`--node-min-width-${type}`, `${px}px`);
  }
  // text 卡面排版常量（TextNodeSettings）：app.css 的 .text-node / .node-body / .node-surface 消费
  const tn = TEXT_NODE;
  root.style.setProperty("--text-node-font-px", `${tn.fontSizePx}px`);
  root.style.setProperty("--text-node-line-height", `${tn.lineHeight}`);
  root.style.setProperty("--text-node-content-pad", `${tn.contentPaddingYPx}px ${tn.contentPaddingXPx}px`);
  root.style.setProperty("--text-node-min-height", `${tn.contentMinHeightPx}px`);
  root.style.setProperty("--node-body-padding", `${tn.bodyPaddingPx}px`);
  root.style.setProperty("--node-surface-border-w", `${tn.surfaceBorderPx}px`);
  root.style.setProperty("--audio-split-list-max-h", `${AUDIO_SPLIT_LIST.maxHeightPx}px`);
  // 序列帧条几何：app.css 的 .sequence-frame-strip / .sequence-frame-thumb 消费
  const sf = SEQUENCE_FRAME_STRIP;
  root.style.setProperty("--seq-strip-thumb-w", `${sf.thumbWidthPx}px`);
  root.style.setProperty("--seq-strip-thumb-h", `${sf.thumbHeightPx}px`);
  root.style.setProperty("--seq-strip-gap", `${sf.gapPx}px`);
  root.style.setProperty("--seq-strip-max-h", `${sf.maxHeightPx}px`);
}
