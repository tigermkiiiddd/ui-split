/**
 * 拆 UI 面板的图标（内联 SVG，无外部图标库：项目没有图标依赖，不引 CDN、不用 emoji）。
 * 线性风格，颜色取 currentColor，由外层 data-tone / color 决定。
 */

export type UiSplitIconName =
  | "check"
  | "x"
  | "eye"
  | "loader"
  | "lock"
  | "circle"
  | "typography"
  | "scissors"
  | "contrast"
  | "eraser"
  | "photo"
  | "quote"
  | "focus"
  | "filter"
  | "history"
  | "stop"
  | "pause"
  | "ban"
  | "list"
  | "search"
  | "crop"
  | "stack"
  | "flag"
  | "cpu"
  | "coin"
  | "arrow"
  | "grid"
  | "maximize"
  | "chevronLeft"
  | "chevronRight";

type IconNode =
  | { t: "path"; d: string; fill?: boolean }
  | { t: "circle"; cx: number; cy: number; r: number; fill?: boolean }
  | { t: "rect"; x: number; y: number; w: number; h: number; rx?: number; fill?: boolean };

const ICONS: Record<UiSplitIconName, readonly IconNode[]> = {
  check: [{ t: "path", d: "M20 6 9 17l-5-5" }],
  x: [{ t: "path", d: "M18 6 6 18M6 6l12 12" }],
  eye: [{ t: "path", d: "M2 12s3.5-7 10-7 10 7 10 7-3.5 7-10 7S2 12 2 12Z" }, { t: "circle", cx: 12, cy: 12, r: 3 }],
  loader: [{ t: "path", d: "M12 3a9 9 0 1 0 9 9" }],
  lock: [{ t: "rect", x: 5, y: 11, w: 14, h: 10, rx: 2 }, { t: "path", d: "M8 11V7a4 4 0 0 1 8 0v4" }],
  circle: [{ t: "circle", cx: 12, cy: 12, r: 8 }],
  typography: [{ t: "path", d: "M4 7V5h16v2M12 5v14M9 19h6" }],
  scissors: [
    { t: "circle", cx: 6, cy: 6, r: 3 },
    { t: "circle", cx: 6, cy: 18, r: 3 },
    { t: "path", d: "M8.1 8.1 20 20M8.1 15.9 20 4" },
  ],
  contrast: [{ t: "circle", cx: 12, cy: 12, r: 9 }, { t: "path", d: "M12 3a9 9 0 0 1 0 18Z", fill: true }],
  eraser: [{ t: "path", d: "M20 20H9L4 15l9.5-9.5a2 2 0 0 1 2.8 0l4.2 4.2a2 2 0 0 1 0 2.8L13 20" }],
  photo: [
    { t: "rect", x: 3, y: 3, w: 18, h: 18, rx: 2 },
    { t: "circle", cx: 8.5, cy: 8.5, r: 1.5 },
    { t: "path", d: "M21 15l-5-5L5 21" },
  ],
  quote: [{ t: "path", d: "M10 8H6a2 2 0 0 0-2 2v4a2 2 0 0 0 2 2h2v2M20 8h-4a2 2 0 0 0-2 2v4a2 2 0 0 0 2 2h2v2" }],
  focus: [
    { t: "circle", cx: 12, cy: 12, r: 8 },
    { t: "circle", cx: 12, cy: 12, r: 3 },
    { t: "path", d: "M12 2v3M12 19v3M2 12h3M19 12h3" },
  ],
  filter: [{ t: "path", d: "M3 4h18l-7 9v6l-4 2v-8z" }],
  history: [{ t: "path", d: "M3 12a9 9 0 1 0 3-6.7L3 8" }, { t: "path", d: "M3 3v5h5M12 7v5l3 2" }],
  stop: [{ t: "rect", x: 6, y: 6, w: 12, h: 12, rx: 1, fill: true }],
  pause: [{ t: "path", d: "M9 5v14M15 5v14" }],
  ban: [{ t: "circle", cx: 12, cy: 12, r: 9 }, { t: "path", d: "M5.6 5.6l12.8 12.8" }],
  list: [{ t: "path", d: "M9 6h11M9 12h11M9 18h11M4 6h.01M4 12h.01M4 18h.01" }],
  search: [{ t: "circle", cx: 11, cy: 11, r: 7 }, { t: "path", d: "M21 21l-4.3-4.3" }],
  crop: [{ t: "path", d: "M6 2v14a2 2 0 0 0 2 2h14M18 22V8a2 2 0 0 0-2-2H2" }],
  stack: [{ t: "path", d: "M12 2 2 7l10 5 10-5-10-5zM2 17l10 5 10-5M2 12l10 5 10-5" }],
  flag: [{ t: "path", d: "M4 22V4M4 15s2-2 6-2 6 2 10 2V4s-2 2-6 2-6-2-10-2" }],
  cpu: [
    { t: "rect", x: 5, y: 5, w: 14, h: 14, rx: 2 },
    { t: "rect", x: 9, y: 9, w: 6, h: 6, rx: 1 },
    { t: "path", d: "M9 1v4M15 1v4M9 19v4M15 19v4M1 9h4M1 15h4M19 9h4M19 15h4" },
  ],
  arrow: [{ t: "path", d: "M5 12h14M13 6l6 6-6 6" }],
  grid: [
    { t: "rect", x: 3, y: 3, w: 7, h: 7, rx: 1.5 },
    { t: "rect", x: 14, y: 3, w: 7, h: 7, rx: 1.5 },
    { t: "rect", x: 3, y: 14, w: 7, h: 7, rx: 1.5 },
    { t: "rect", x: 14, y: 14, w: 7, h: 7, rx: 1.5 },
  ],
  maximize: [{ t: "rect", x: 4, y: 4, w: 16, h: 16, rx: 2 }],
  chevronLeft: [{ t: "path", d: "M15 18l-6-6 6-6" }],
  chevronRight: [{ t: "path", d: "M9 18l6-6-6-6" }],
  coin: [
    { t: "circle", cx: 12, cy: 12, r: 9 },
    { t: "path", d: "M15 9.5c-.5-1-1.6-1.5-3-1.5-1.8 0-3 .8-3 2s1.2 1.8 3 2 3 .7 3 2-1.2 2-3 2c-1.4 0-2.6-.6-3-1.6" },
    { t: "path", d: "M12 6v2M12 16v2" },
  ],
};

function renderNode(n: IconNode, key: number) {
  const fill = n.fill ? "currentColor" : "none";
  switch (n.t) {
    case "path":
      return <path key={key} d={n.d} fill={fill} />;
    case "circle":
      return <circle key={key} cx={n.cx} cy={n.cy} r={n.r} fill={fill} />;
    case "rect":
      return <rect key={key} x={n.x} y={n.y} width={n.w} height={n.h} rx={n.rx} fill={fill} />;
  }
}

export function UiSplitIcon({
  name,
  size = 14,
  spin = false,
}: {
  name: UiSplitIconName;
  size?: number;
  /** 转圈（在抠）。 */
  spin?: boolean;
}) {
  return (
    <svg
      className={spin ? "ui-split-icon ui-split-spin" : "ui-split-icon"}
      width={size}
      height={size}
      viewBox="0 0 24 24"
      fill="none"
      stroke="currentColor"
      strokeWidth={2}
      strokeLinecap="round"
      strokeLinejoin="round"
      aria-hidden="true"
      focusable="false"
    >
      {ICONS[name].map((n, i) => renderNode(n, i))}
    </svg>
  );
}
