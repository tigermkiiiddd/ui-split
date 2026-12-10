// 文案入口：类型、按语言取表、以及非 React 代码用的 msg()。
import type { Locale } from "../shared/i18n/locale";
import { en } from "./en";
import { getLocale } from "./store";
import { zhCN } from "./zh-CN";

// 插值与复数统一从这里取（实现在 format.ts）。
export { fmt, plural } from "./format";

export type Messages = typeof zhCN;

const CATALOG: Record<Locale, Messages> = {
  "zh-CN": zhCN,
  en,
};

export function messagesFor(locale: Locale): Messages {
  return CATALOG[locale];
}

/**
 * 非 React 代码（graph/*.ts、api.ts、hook 的辅助函数等）取当前语言文案。
 * 每次调用都按当时的语言求值；模块顶层常量不要存 msg().xxx 的结果，应包成函数或在用时调用。
 */
export function msg(): Messages {
  return messagesFor(getLocale());
}

/**
 * 判断一个已存的值是否等于某条文案的任一语言版本（中文或英文）。
 * 用于识别「默认名」：默认名按创建时的界面语言写进作品，后续匹配不能只认当前语言，
 * 旧存档里的中文默认名与新存档的英文默认名都要认。仅用于比对，展示一律走 msg()。
 */
export function isLocaleTextOf(pick: (m: Messages) => string, value: string): boolean {
  return pick(messagesFor("zh-CN")) === value || pick(messagesFor("en")) === value;
}
