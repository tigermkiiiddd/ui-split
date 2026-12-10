import { useLayoutEffect, useMemo, useRef, useState, type CSSProperties, type RefObject } from "react";
import { fitPromptBoxHeight, promptPanelWidth, promptPanelWidthPx } from "../graph/promptBoxSize";

/**
 * 节点 action 提示词框：长文本按配置加宽面板并撑高 textarea（上限内）；调用方也可指定固定宽度。
 * 默认宽度 = max(按提示词文本估算, 底栏 .gp-footer 自然宽实测并封顶 actionMaxWidthPx)，夹在 settings promptCard 的 min/max 内。
 * 底栏是 nowrap 弹性行、控件随模型 capabilities 增减，只按文本长度估算必然失配——实测才跟得住实际内容；
 * 但实测值必须封顶（actionMaxWidthPx）：动作行宽度不该由控件数量无限决定，超限交给底栏自身压缩
 * （见 app.css .gp-footer 的 min-width:0 / overflow-x），否则动作越加越多、卡片被一路撑到 maxWidthPx。
 * footerRef 挂到 `.gp-footer`；fitWidthPx 即底栏实测宽（无提示词框的极简面板可只用它）。
 * 高度按内容动态适应（promptCard.minLines..maxLines 行，超出滚动），见 fitPromptBoxHeight。
 */
export function usePromptBoxFit(
  prompt: string,
  linkedPrompt?: string,
  fixedWidthPx?: number,
): {
  taRef: RefObject<HTMLTextAreaElement | null>;
  capsuleRef: RefObject<HTMLDivElement | null>;
  footerRef: RefObject<HTMLDivElement | null>;
  panelStyle: CSSProperties;
  fitWidthPx: number;
} {
  const taRef = useRef<HTMLTextAreaElement>(null);
  const capsuleRef = useRef<HTMLDivElement>(null);
  const footerRef = useRef<HTMLDivElement>(null);
  const [fitWidthPx, setFitWidthPx] = useState(0);
  const textWidthPx = useMemo(() => promptPanelWidthPx(prompt, linkedPrompt), [prompt, linkedPrompt]);
  const fittedWidthPx = useMemo(() => promptPanelWidth(textWidthPx, fitWidthPx), [textWidthPx, fitWidthPx]);
  const widthPx = fixedWidthPx ?? fittedWidthPx;
  const panelStyle = useMemo(() => ({ width: widthPx } satisfies CSSProperties), [widthPx]);

  // 默认宽度模式才测底栏；固定宽度面板不需要按 controls 自适应。
  // 底栏实测：临时解除父宽约束（max-content）读 offsetWidth 后还原，绘制前完成、无闪烁。
  // 只在底栏内容真变时复测（MutationObserver：控件显隐/文案/禁用态变化都会改 DOM）——
  // 打字只动 textarea，不碰底栏，不再每击一键量一次。
  // attributeFilter 排除 style：测量的临时改宽本身不回环触发。
  useLayoutEffect(() => {
    const el = footerRef.current;
    if (!el || fixedWidthPx != null) return;
    const measure = () => {
      const prev = el.style.width;
      el.style.width = "max-content";
      const w = Math.ceil(el.offsetWidth) + 2; // +2 兜底亚像素取整，防临界挤压
      el.style.width = prev;
      setFitWidthPx((cur) => (cur === w ? cur : w));
    };
    measure();
    const mo = new MutationObserver(measure);
    mo.observe(el, {
      subtree: true,
      childList: true,
      characterData: true,
      attributes: true,
      attributeFilter: ["class", "hidden", "disabled", "value", "selected"],
    });
    return () => mo.disconnect();
  }, [fixedWidthPx]);

  useLayoutEffect(() => {
    const el = capsuleRef.current ?? taRef.current;
    if (el) fitPromptBoxHeight(el);
  }, [prompt, linkedPrompt, widthPx, capsuleRef, taRef]);

  return { taRef, capsuleRef, footerRef, panelStyle, fitWidthPx };
}
