// React 侧取文案：语言切换时订阅者重渲染。
import { useSyncExternalStore } from "react";
import type { Locale } from "../shared/i18n/locale";
import { messagesFor, type Messages } from "./messages";
import { getLocale, subscribe } from "./store";

export function useLocale(): Locale {
  return useSyncExternalStore(subscribe, getLocale, getLocale);
}

export function useMessages(): Messages {
  return messagesFor(useLocale());
}
