/**
 * 图层行的眼睛列按钮（纯展示）。
 * 图层行里没有 onClick：点按由列表手势按 data-role="eye" 认出处理；
 * 叠加层开关不在列表里，直接传 onClick。
 */
export function EyeToggle({ visible, title, onClick }: { visible: boolean; title: string; onClick?: () => void }) {
  return (
    <button type="button" className="le-lp-eye" data-role="eye" tabIndex={-1} title={title} aria-pressed={onClick ? visible : undefined} onClick={onClick}>
      {visible ? "👁" : ""}
    </button>
  );
}
