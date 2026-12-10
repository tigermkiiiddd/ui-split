// 编辑器的当前语言（模块级单例，非 React 与 React 共用同一份）。
// 初值：用户存过的选择（localStorage `sp-lang`）优先，否则按 navigator.languages 检测。
// setLocale = 持久化 + 同步 <html lang> + 通知订阅者（React 侧经 useMessages 重渲染）。
import {
  LOCALE_STORAGE_KEY,
  detectLocale,
  parseStoredLocale,
  type Locale,
} from "../shared/i18n/locale";

function readStoredLocale(): Locale | null {
  try {
    return parseStoredLocale(localStorage.getItem(LOCALE_STORAGE_KEY));
  } catch {
    return null; // 存储不可用（隐私模式、被禁用）：回落到检测
  }
}

function detectFromBrowser(): Locale {
  if (typeof navigator === "undefined") return detectLocale([]);
  return detectLocale(navigator.languages?.length ? navigator.languages : [navigator.language]);
}

let current: Locale = readStoredLocale() ?? detectFromBrowser();
const listeners = new Set<() => void>();

export function getLocale(): Locale {
  return current;
}

export function setLocale(next: Locale): void {
  try {
    localStorage.setItem(LOCALE_STORAGE_KEY, next);
  } catch {
    // 存储被禁用：本次选择只在内存里生效，不记住
  }
  if (typeof document !== "undefined") document.documentElement.lang = next;
  if (next === current) return;
  current = next;
  for (const fn of listeners) fn();
}

export function subscribe(listener: () => void): () => void {
  listeners.add(listener);
  return () => {
    listeners.delete(listener);
  };
}
