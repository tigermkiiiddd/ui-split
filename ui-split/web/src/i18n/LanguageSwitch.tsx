import type { Locale } from "../shared/i18n/locale";
import { messagesFor } from "./messages";
import { setLocale } from "./store";
import { useLocale } from "./useMessages";

const OPTIONS: ReadonlyArray<{ value: Locale; key: "langZh" | "langEn" }> = [
  { value: "zh-CN", key: "langZh" },
  { value: "en", key: "langEn" },
];

export function LanguageSwitch() {
  const locale = useLocale();
  const m = messagesFor(locale);

  return (
    <div className="lang-seg" role="group" aria-label={m.common.languageGroup}>
      {OPTIONS.map((opt) => (
        <button
          key={opt.value}
          type="button"
          aria-pressed={locale === opt.value}
          className={locale === opt.value ? "active" : undefined}
          onClick={() => setLocale(opt.value)}
        >
          {m.common[opt.key]}
        </button>
      ))}
    </div>
  );
}
