import type { Guide } from "./guides";
import type { LayerDoc } from "./layerDoc";

/**
 * 版本草稿（ui-split 产品口径）。
 *
 * 草稿归后端：键 = (screenId, versionKey)，versionKey = screen 的版本身份（screen_versions.version_key）。
 * 一个版本至多一份草稿；草稿内容 = 图层文档 + 操作栈，存取只走 `api.ts` 的 `/api/layer-draft*`。
 * 这里只放纯类型与纯函数（引用形态的转换、深度判定），不碰网络、不碰存储。
 *
 * 文档里的像素引用有两种形态（同一份文档在两侧使用）：
 * - **存储形态**（后端 / 操作栈 / 保存入口）：`draft-blob:<hash>`（草稿像素块），或资产直链（已登记图层）；
 * - **编辑器形态**（LayerEditor 的 live 文档）：草稿像素块换成可取的 `/api/layer-draft/blob?…` 直链，
 *   装载器按 url 拉字节。两者之间只经 `draftBlobRef` / `draftBlobFetchUrl` 互转。
 */

/** 草稿键。 */
export interface LayerDraftScope {
  /** 界面 id（本产品的一等资源身份）。 */
  screenId: string;
  /** 版本身份（screen 的 versions 条目，非图哈希）。 */
  versionKey: string;
}

/**
 * 草稿会话态（参考图叠图 + 参考线）。后端草稿的 `session` 字段，与文档同键存放，不进操作栈。
 * `url` 存储形态：资产直链 / `draft-blob:<hash>`（自带图字节上传为草稿像素块）。
 */
export interface LayerDraftSession {
  reference?: { label: string; opacity: number; visible: boolean; url: string };
  guides?: Guide[];
}

/** 草稿像素块的引用前缀（文档 layer.url / maskUrl 里出现）。 */
export const DRAFT_BLOB_PREFIX = "draft-blob:";

const DRAFT_BLOB_PATH = "/api/layer-draft/blob";
const HASH_RE = /^[0-9a-f]{16}$/;

/** 草稿像素块的存储引用：`draft-blob:<hash>`。 */
export function draftBlobRef(hash: string): string {
  return DRAFT_BLOB_PREFIX + hash;
}

/** 存储引用 → hash；不是草稿引用返回 null。 */
export function draftBlobHashOfRef(ref: string | null | undefined): string | null {
  if (!ref || !ref.startsWith(DRAFT_BLOB_PREFIX)) return null;
  const hash = ref.slice(DRAFT_BLOB_PREFIX.length);
  return HASH_RE.test(hash) ? hash : null;
}

/** 草稿像素块的可取直链（编辑器装载用；与后端 blob 路由同口径：screenId + hash）。 */
export function draftBlobFetchUrl(scope: Pick<LayerDraftScope, "screenId">, hash: string): string {
  const q = new URLSearchParams({
    screenId: scope.screenId,
    hash,
  });
  return `${DRAFT_BLOB_PATH}?${q.toString()}`;
}

/** 可取直链 → hash（编辑器形态转回存储形态时用）；不是草稿像素块直链返回 null。 */
export function draftBlobHashOfFetchUrl(url: string | null | undefined): string | null {
  if (!url || !url.startsWith(DRAFT_BLOB_PATH + "?")) return null;
  const hash = new URLSearchParams(url.slice(DRAFT_BLOB_PATH.length + 1)).get("hash");
  return hash && HASH_RE.test(hash) ? hash : null;
}

/** 草稿键的查询串（与后端 `TryReadDraftKey` 同口径：screenId / versionKey 全走 query）。 */
export function draftScopeQuery(scope: LayerDraftScope): string {
  const q = new URLSearchParams({
    screenId: scope.screenId,
    versionKey: scope.versionKey,
  });
  return q.toString();
}

/** 草稿键的稳定串（换键即重开草稿用）。 */
export function draftScopeKeyOf(scope: LayerDraftScope | undefined): string {
  if (!scope) return "";
  return [scope.screenId, scope.versionKey].join("|");
}

/** 撤销深度：当前游标之前还有几步可撤销。 */
export function draftUndoDepth(cursor: number): number {
  return Math.max(0, cursor);
}

/** 重做深度：游标之后还有几步可重做。 */
export function draftRedoDepth(cursor: number, stepCount: number): number {
  return Math.max(0, stepCount - cursor);
}

/**
 * 后端草稿 DTO（`GET/POST /api/layer-draft*` 的 draft 字段）。
 * 撤销历史只给步数 stepCount（不下发步内容：每步整份文档，体积大；前端只用步数算撤销/重做深度）。
 * hasChanges：草稿文档与该版本原样是否不同（后端唯一判定 `LayerDraftService.HasChanges`，前端不自己比较）。
 */
export interface LayerDraftDto {
  screenId: string;
  versionKey: string;
  revision: number;
  cursor: number;
  updatedAt: number;
  doc: LayerDoc;
  stepCount: number;
  hasChanges: boolean;
}

/** GET /api/layer-draft 的完整返回：草稿与会话态平级（没有草稿时两者均为 null）。 */
export interface LayerDraftGet {
  draft: LayerDraftDto | null;
  session: LayerDraftSession | null;
}

/** 文档的 base64 形态：PNG 字节 → 后端 body（`pngBase64` / `compositePngBase64`）。 */
export function bytesToBase64(buf: ArrayBuffer): string {
  const bytes = new Uint8Array(buf);
  let bin = "";
  const chunk = 0x8000;
  for (let i = 0; i < bytes.length; i += chunk) {
    bin += String.fromCharCode(...bytes.subarray(i, i + chunk));
  }
  return btoa(bin);
}
