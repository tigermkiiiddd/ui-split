import type { ProvidersResponse, UserPrefsBody } from "../types";

/**
 * 设置页的门控：后端在 GET /api/providers 声明 configManaged。
 *
 * 本地单用户版（2026-12-10）：后端恒报 configManaged=false——网页访问者就是运营者本人，
 * provider 配置走原仓库形态的写入口（PUT /api/admin/providers / provider-key，热生效）。
 * 门控本身保留（判据单源在这里，SettingsPanel 只读结果，AGENTS §18）：将来若再要
 * 「平台托管只读」形态，后端把声明翻回来即可，前端不用动。
 */
export interface SettingsGate {
  /** 服务商列表与模型增删改；保存时是否写 providers.json */
  providerEditable: boolean;
  /** Key 写入口（写 .env）：与 providerEditable 同源 */
  keyEditable: boolean;
}

export function settingsGate(configManaged: boolean): SettingsGate {
  return { providerEditable: !configManaged, keyEditable: true };
}

/** 保存时依次写入的目标：托管时只写用户偏好。 */
export function settingsSaveTargets(gate: SettingsGate): Array<"providers" | "userPrefs"> {
  return gate.providerEditable ? ["providers", "userPrefs"] : ["userPrefs"];
}

/** 默认文本模型下拉的值形式："providerId::modelId"；空串 = 未指定。 */
const TEXT_SEP = "::";

/** 下拉值 → PUT /api/user-prefs 报文。空串 → text:null（未指定）；格式不对直接抛错，不静默吞。 */
export function userPrefsBodyOfDefaultText(value: string): UserPrefsBody {
  if (value === "") return { defaults: { text: null } };
  const sep = value.indexOf(TEXT_SEP);
  if (sep <= 0 || sep + TEXT_SEP.length >= value.length) {
    // 内部不变量：下拉值只由本面板生成，格式不对说明代码有误（开发者信息，不做本地化）。
    throw new Error(`invalid default text value: ${value}`);
  }
  return {
    defaults: {
      text: {
        providerId: value.slice(0, sep),
        modelId: value.slice(sep + TEXT_SEP.length),
      },
    },
  };
}

/** GET 回来的 defaults → 下拉的值（空串 = 未指定）。 */
export function defaultTextValueOf(defaults: ProvidersResponse["defaults"]): string {
  const t = defaults?.text;
  return t ? `${t.providerId}${TEXT_SEP}${t.modelId}` : "";
}
