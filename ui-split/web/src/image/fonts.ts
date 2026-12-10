/**
 * 系统字体 + 用户上传字体清单（H 包）：文字工具与属性面板的下拉来源。
 * 单源在后端 GET /api/fonts（SKFontManager + <项目根>/assets/fonts/），前端只缓存显示。
 */
import { api } from "../api";

let list: string[] | null = null;
let loading: Promise<void> | null = null;

/** 按界面装载（单源在后端 GET /api/fonts）。幂等；失败清缓存可重试。 */
export function loadFonts(screenId: string): Promise<void> {
  loading ??= api<{ ok?: boolean; system?: string[]; user?: string[] }>(
    `/api/fonts?screenId=${encodeURIComponent(screenId)}`
  )
    .then((r) => {
      list = [...(r.system ?? []), ...(r.user ?? [])];
    })
    .catch((e) => {
      console.error("fonts load failed", e);
      loading = null;
    });
  return loading;
}

/** 已装载的字体清单；未装载 = null（调用方显示"默认字体"一项即可）。 */
export function fontsList(): string[] | null {
  return list;
}
