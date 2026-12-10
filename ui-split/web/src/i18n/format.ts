// 文案插值与复数。文案表是纯数据（JSON），动态文本用 {name} 占位，在这里替换。
export type FmtParams = Record<string, string | number>;

const PLACEHOLDER = /\{([A-Za-z_][A-Za-z0-9_]*)\}/g;

/**
 * 替换模板里的每个 {name}。没有对应参数的占位保持原样（便于发现漏传的参数）。
 */
export function fmt(template: string, params: FmtParams): string {
  return template.replace(PLACEHOLDER, (whole, name: string) =>
    Object.prototype.hasOwnProperty.call(params, name) ? String(params[name]) : whole,
  );
}

/**
 * 按数量选形式：n === 1 用 one，否则用 other；再按 { n, ...params } 插值。
 */
export function plural(
  n: number,
  forms: { one: string; other: string },
  params?: FmtParams,
): string {
  const template = n === 1 ? forms.one : forms.other;
  return fmt(template, { n, ...params });
}
