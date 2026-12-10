import { useState } from "react";
import { LAYER_EDITOR, type ResolutionTierId } from "../../config/settings";
import { useMessages } from "../../i18n/useMessages";
import "./CanvasPresetPicker.css";

/**
 * 初始界面 = 图形化画布尺寸选择器（2026-11-29 用户定：不要空画布，先挑 UI 比例/尺寸）。
 *
 * **交互结构（2026-11-29 用户定稿）**：
 * 1. **比例**——卡片只选比例（竖屏手机 9:16 / 横屏 16:9 / …），点卡只切比例并高亮；
 * 2. **分辨率档位下拉**——720p / 1080p / 2K / 4K，按短边定档，同一套档位适用于所有比例；
 * 3. **手动输入**（宽 × 高）——可直接改；手动一改，下拉就变「自定义」；
 * 4. **用这个尺寸**——校验通过才进画布。
 *
 * **比例与档位解耦**：切比例保留档位、切档位保留比例，W×H 由两者重算。
 * 档位 = 短边像素，长边 = 短边 × 长短比，两边各取最近的 16 倍数（1080 → 1088）。
 *
 * **16 的倍数**（MOSS / Qwen-Image 生图硬约束）：手动输入不是 16 倍数就在「用这个尺寸」时拒绝并提示，
 * 不静默取整（§20 禁止兜底下游改写）。
 */

/** 一个比例卡：UI 场景名 + 比例（长短比由 w:h 决定，画幅方向随之确定）。 */
export interface CanvasRatio {
  id: string;
  /** UI 场景名（文案键取 layerEditor.canvasPicker.presets） */
  nameKey: "portraitPhone" | "landscapePhone" | "tabletPortrait" | "tabletLandscape" | "square" | "ultrawide" | "threeTwo";
  ratio: { w: number; h: number };
}

/** 比例卡清单（单源）：只定比例，分辨率由档位 × 比例算出。 */
export const CANVAS_PRESETS: readonly CanvasRatio[] = [
  { id: "portraitPhone", nameKey: "portraitPhone", ratio: { w: 9, h: 16 } },
  { id: "landscapePhone", nameKey: "landscapePhone", ratio: { w: 16, h: 9 } },
  { id: "tabletPortrait", nameKey: "tabletPortrait", ratio: { w: 3, h: 4 } },
  { id: "tabletLandscape", nameKey: "tabletLandscape", ratio: { w: 4, h: 3 } },
  { id: "square", nameKey: "square", ratio: { w: 1, h: 1 } },
  { id: "ultrawide", nameKey: "ultrawide", ratio: { w: 21, h: 9 } },
  { id: "threeTwo", nameKey: "threeTwo", ratio: { w: 3, h: 2 } },
];

/** 生图模型的画布对齐倍数（MOSS / Qwen-Image 硬约束：宽高必须是它的整数倍）。 */
export const CANVAS_SIZE_MULTIPLE = 16;

/** 单边是否合法：16 的倍数且在界面上下限之间。 */
export function isValidCanvasSide(v: number): boolean {
  return (
    Number.isInteger(v) &&
    v % CANVAS_SIZE_MULTIPLE === 0 &&
    v >= LAYER_EDITOR.minCanvasSidePx &&
    v <= LAYER_EDITOR.maxCanvasSidePx
  );
}

/** 就近的合法值（自定义输入被拒时提示用）：16 的倍数夹进上下限。 */
export function nearestCanvasSide(v: number): number {
  const n = Math.round(Number.isFinite(v) ? v : CANVAS_SIZE_MULTIPLE);
  const snapped = Math.round(n / CANVAS_SIZE_MULTIPLE) * CANVAS_SIZE_MULTIPLE;
  return Math.min(
    LAYER_EDITOR.maxCanvasSidePx,
    Math.max(Math.ceil(LAYER_EDITOR.minCanvasSidePx / CANVAS_SIZE_MULTIPLE) * CANVAS_SIZE_MULTIPLE, snapped)
  );
}

/** 按 16 的倍数就近取整（不夹上限：超上限交给档位禁用，不静默改值）。 */
function snapToMultiple(v: number): number {
  return Math.round(v / CANVAS_SIZE_MULTIPLE) * CANVAS_SIZE_MULTIPLE;
}

/** 档位 × 比例 → W×H：档位是短边，长边 = 短边 × 长短比；两边各取 16 倍数。 */
export function sizeForTier(ratio: { w: number; h: number }, shortPx: number): { w: number; h: number } {
  const long = snapToMultiple((shortPx * Math.max(ratio.w, ratio.h)) / Math.min(ratio.w, ratio.h));
  const short = snapToMultiple(shortPx);
  return ratio.h > ratio.w ? { w: short, h: long } : { w: long, h: short };
}

/** 某比例下全部档位的结果；超过 maxSide（默认 = 编辑器画布上限）的档位 fits=false，界面上禁用。 */
export function tierOptionsFor(
  ratio: { w: number; h: number },
  maxSide: number = LAYER_EDITOR.maxCanvasSidePx
): Array<{ id: ResolutionTierId; shortPx: number; w: number; h: number; fits: boolean }> {
  return LAYER_EDITOR.canvasPicker.resolutionTiers.map((t) => {
    const size = sizeForTier(ratio, t.shortPx);
    return { id: t.id, shortPx: t.shortPx, ...size, fits: size.w <= maxSide && size.h <= maxSide };
  });
}

/* 比例示意图的展示盒子（纯展示常量，不与 CSS 共用尺寸：边长在 JS 里算、只由 class 给外观）。
   盒子取正方形，图 = 按 max(宽,高) 缩放到盒子的真实宽高比矩形。 */
const THUMB_BOX_PX = 56;

function thumbSizeOf(w: number, h: number): { width: number; height: number } {
  const scale = THUMB_BOX_PX / Math.max(w, h);
  return { width: Math.max(2, Math.round(w * scale)), height: Math.max(2, Math.round(h * scale)) };
}

/** 下拉里「自定义」选项的固定值（与档位 id 区分开）。 */
const CUSTOM_OPTION = "custom";

export function CanvasPresetPicker({
  onPick,
  onLoadDemo,
  loadingDemo = false,
  loggedIn = true,
}: {
  onPick: (w: number, h: number) => void;
  onLoadDemo?: () => void;
  loadingDemo?: boolean;
  loggedIn?: boolean;
}) {
  const m = useMessages().layerEditor.canvasPicker;
  /** 尺寸草稿（字符串，点「用这个尺寸」时才校验——中间态不改写，同 useSizeDraft 口径）。 */
  const [wText, setWText] = useState(String(LAYER_EDITOR.newCanvasSidePx));
  const [hText, setHText] = useState(String(LAYER_EDITOR.newCanvasSidePx));
  const [error, setError] = useState<string | null>(null);
  /** 当前选中的比例（点比例卡只切比例，不进画布——2026-11-29 用户定）。 */
  const [ratioId, setRatioId] = useState<string | null>(null);
  /** 当前分辨率档位（切比例不动它；默认 1080p）。 */
  const [tierId, setTierId] = useState<ResolutionTierId>(LAYER_EDITOR.canvasPicker.defaultTierId);
  /** 尺寸来源：preset=由比例×档位算出的（下拉显示档位）；custom=手动改的（下拉显示「自定义」）。 */
  const [source, setSource] = useState<"preset" | "custom">("preset");

  const selectedRatio = CANVAS_PRESETS.find((p) => p.id === ratioId) ?? null;
  const tiers = selectedRatio ? tierOptionsFor(selectedRatio.ratio) : [];

  /** 下拉的当前值：未选比例 → 空（占位）；手动改过 → 自定义；否则 → 当前档位。 */
  const dropdownValue = !selectedRatio ? "" : source === "custom" ? CUSTOM_OPTION : tierId;

  /** 按比例 × 档位算 W×H 并填入输入框（比例卡、档位下拉共用）。 */
  const fillFromTier = (ratio: { w: number; h: number }, id: ResolutionTierId) => {
    const size = sizeForTier(ratio, LAYER_EDITOR.canvasPicker.resolutionTiers.find((t) => t.id === id)!.shortPx);
    setWText(String(size.w));
    setHText(String(size.h));
    setSource("preset");
    setError(null);
  };

  /** 点比例卡：只切比例，档位保留；W×H 按当前档位重算。 */
  const selectRatio = (p: CanvasRatio) => {
    setRatioId(p.id);
    fillFromTier(p.ratio, tierId);
  };

  /** 选分辨率档位：比例保留；W×H 按当前比例重算。 */
  const selectTier = (id: ResolutionTierId) => {
    setTierId(id);
    if (selectedRatio) fillFromTier(selectedRatio.ratio, id);
  };

  /** 手动改输入：下拉变「自定义」。 */
  const editManual = (set: (v: string) => void) => (e: React.ChangeEvent<HTMLInputElement>) => {
    set(e.target.value);
    setSource("custom");
    setError(null);
  };

  /** 点「用这个尺寸」：校验通过才进画布（这是唯一进入编辑态的入口）。 */
  const confirm = () => {
    const w = Number(wText);
    const h = Number(hText);
    if (!isValidCanvasSide(w) || !isValidCanvasSide(h)) {
      setError(m.invalidMultiple);
      return;
    }
    onPick(w, h);
  };

  return (
    <div className="le-cp" role="group" aria-label={m.title}>
      <div className="le-cp-head">
        <div className="le-cp-title">{m.title}</div>
        <div className="le-cp-hint">{m.hint}</div>
      </div>

      {/* 1. 比例：卡片只切比例 */}
      <div className="le-cp-grid">
        {CANVAS_PRESETS.map((p) => {
          const thumb = thumbSizeOf(p.ratio.w, p.ratio.h);
          const on = ratioId === p.id;
          return (
            <div
              className={"le-cp-card" + (on ? " on" : "")}
              key={p.id}
              role="button"
              tabIndex={0}
              title={m.pickTitle}
              onClick={() => selectRatio(p)}
              onKeyDown={(e) => {
                if (e.key === "Enter" || e.key === " ") {
                  e.preventDefault();
                  selectRatio(p);
                }
              }}
            >
              <div className="le-cp-thumb">
                <span className="le-cp-shape" style={{ width: thumb.width, height: thumb.height }} />
              </div>
              <div className="le-cp-name">{m.presets[p.nameKey]}</div>
              <div className="le-cp-ratio">{`${p.ratio.w}:${p.ratio.h}`}</div>
            </div>
          );
        })}
      </div>

      {/* 2-4. 分辨率档位下拉 + 手动输入 + 用这个尺寸 */}
      <div className="le-cp-custom">
        <span className="le-cp-custom-label">{m.custom}</span>
        <select
          className="le-cp-select"
          value={dropdownValue}
          disabled={!selectedRatio}
          title={!selectedRatio ? m.pickRatioFirst : undefined}
          onChange={(e) => {
            if (e.target.value === CUSTOM_OPTION || e.target.value === "") return;
            selectTier(e.target.value as ResolutionTierId);
          }}
        >
          {!selectedRatio && <option value="">{m.pickRatioFirst}</option>}
          {tiers.map((t) => (
            <option key={t.id} value={t.id} disabled={!t.fits}>
              {m.tiers[t.id]}
              {t.fits ? ` · ${t.w}×${t.h}` : ` · ${m.tierTooLarge}`}
            </option>
          ))}
          {selectedRatio && <option value={CUSTOM_OPTION}>{m.customOption}</option>}
        </select>
        <label className="le-label">
          {m.width}
          <input
            type="number"
            className="le-num"
            min={LAYER_EDITOR.minCanvasSidePx}
            max={LAYER_EDITOR.maxCanvasSidePx}
            step={CANVAS_SIZE_MULTIPLE}
            value={wText}
            onChange={editManual(setWText)}
          />
        </label>
        <span className="le-cp-times">×</span>
        <label className="le-label">
          {m.height}
          <input
            type="number"
            className="le-num"
            min={LAYER_EDITOR.minCanvasSidePx}
            max={LAYER_EDITOR.maxCanvasSidePx}
            step={CANVAS_SIZE_MULTIPLE}
            value={hText}
            onChange={editManual(setHText)}
          />
        </label>
        <button type="button" className="le-cp-apply" onClick={confirm}>
          {m.apply}
        </button>
      </div>

      {error && <div className="le-cp-error">{error}</div>}
      <div className="le-cp-note">{m.multipleNote}</div>
      {onLoadDemo && (
        <div className="le-cp-demo">
          <button
            type="button"
            className="le-cp-demo-btn"
            disabled={loadingDemo}
            onClick={onLoadDemo}
          >
            {loadingDemo ? m.loadingProject : m.loadDemo}
          </button>
          <div className="le-cp-demo-hint">
            {loggedIn ? m.loadDemoHint : m.loadDemoGuestHint}
          </div>
        </div>
      )}
    </div>
  );
}
