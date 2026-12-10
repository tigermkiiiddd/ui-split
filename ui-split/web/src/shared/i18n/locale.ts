// 语言的纯函数（editor 与 platform 共用的唯一真相）：支持列表、默认语言、存储键、
// 解析存储值、从浏览器语言列表判定语言。零依赖、不碰 DOM，可在任何运行环境直接 import。

export const SUPPORTED_LOCALES = ["zh-CN", "en"] as const;
export type Locale = (typeof SUPPORTED_LOCALES)[number];

export const DEFAULT_LOCALE: Locale = "en";
/** 两个应用共用同一个 localStorage 键，用户在一处选的语言另一处也生效。 */
export const LOCALE_STORAGE_KEY = "sp-lang";

/** 存储值不是受支持的语言（含缺失）返回 null，由调用方改走自动检测。 */
export function parseStoredLocale(raw: unknown): Locale | null {
  return SUPPORTED_LOCALES.find((l) => l === raw) ?? null;
}

const ZH_PATTERN = /^zh(?:[-_]|$)/i;

/** 浏览器语言列表里只要有 zh* 就用简体中文，其余一律英文。 */
export function detectLocale(navigatorLanguages: readonly string[]): Locale {
  return navigatorLanguages.some((l) => ZH_PATTERN.test(l)) ? "zh-CN" : DEFAULT_LOCALE;
}
