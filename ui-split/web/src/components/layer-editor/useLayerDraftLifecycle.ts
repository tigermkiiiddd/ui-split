import { useCallback, useEffect, useRef, useState } from "react";
import {
  clientLog,
  deleteLayerDraft,
  fetchLayerDraft,
  LayerDraftConflictError,
  openLayerDraft,
  putLayerDraftBlob,
  redoLayerDraft,
  saveScreenVersion,
  setLayerDraftSession,
  setLayerDraftView,
  stepLayerDraft,
  undoLayerDraft,
  type ScreenVersionSaveResult,
  type LayerDraftMutation,
} from "../../api";
import { useServerEvents } from "../../hooks/useServerEvents";
import { fmt, msg } from "../../i18n/messages";
import type { Guide } from "../../image/guides";
import {
  bytesToBase64,
  draftBlobFetchUrl,
  draftBlobHashOfFetchUrl,
  draftBlobHashOfRef,
  draftBlobRef,
  draftRedoDepth,
  draftScopeKeyOf,
  draftUndoDepth,
  type LayerDraftDto,
  type LayerDraftScope,
  type LayerDraftSession,
} from "../../image/layerDraft";
import type { LayerDoc } from "../../image/layerDoc";
import { mergeStepDoc } from "../../image/layerDraftMerge";
import { putDoc } from "../../storage/idb";
import { loadPixelCanvas } from "../../image/pixelSource";
import { canvasToPngBytes, historyLabelOf, keepSelectedLayer, type DraftHistorySink, type EditorLoop, type UndoEntry } from "./useEditorLoop";
import { maskReusableIds } from "./pixelReuse";

/**
 * 版本草稿生命周期（施工方案 §5）：草稿归后端，编辑器只是它的一个视图。
 *
 * - **打开**：`open(scope)`，种子由后端按该版本的图层文档（无则版本图）或该帧图生成；前端不构造种子。
 *   打开后再 `GET` 一次取平级的 `session`（参考图/参考线）恢复。
 * - **提交 = 一步**：`DraftHistorySink.record` 同步克隆本步脏层像素，排进串行队列：上传像素块 → `step`。
 * - **CAS 冲突**：别处（agent）已推过步。重取最新文档，按图层三方合并（见 `layerDraftMerge.ts`）：
 *   本步改过的图层以本地为准写到最新文档上，别人改的其它图层保留，再重推这一步。同一图层两边都改了
 *   才记冲突并以本地为准（人优先）。最多重试 3 次。
 * - **保存版本**：`saveVersion` 先排空队列，再由后端保存入口落版本。成功后本端切到新版本
 *   （新 versionKey = 后端返回的 variantId）并重开草稿（种子由后端从新版本生成）。
 * - **撤销 / 重做**：整个转给后端操作栈（队列之后执行）。
 * - **会话态**：参考图与参考线变化后防抖写入（不推进 revision、不进 CAS、不产生操作栈步）。
 * - **丢弃**：删草稿，再 open（后端重新按版本种子）。
 * - **agent 写入**：SSE `drafts` 排队回源；revision 与本端相同则跳过（自己的回声不重载）。
 *
 * 代号（gen）：换草稿键 / 丢弃时递增，旧代的排队任务整段跳过。
 */

/** 草稿状态快照：hasChanges 只跟随后端最近一次草稿 DTO（唯一判定在后端 LayerDraftService.HasChanges）。 */
type Info = { cursor: number; stepCount: number; revision: number; pending: number; hasChanges: boolean };

/** 一次提交要上传的像素副本（录制时同步克隆，之后原地笔画不会串进这一步）。 */
interface StepJob {
  gen: number;
  label: string;
  doc: LayerDoc;
  base: Map<string, HTMLCanvasElement>;
  mask: Map<string, HTMLCanvasElement>;
}

/** 编辑器里的会话态快照（参考图叠图 + 参考线）。`blob` 只有自带图才有，写入时上传为草稿像素块。 */
export interface LayerDraftSessionLive {
  reference?: { label: string; opacity: number; visible: boolean; url: string; blob?: Blob };
  guides?: Guide[];
}

export interface LayerDraftLifecycle {
  /** 有已应用的草稿改动（保存 / 丢弃按钮据此可用）；排队中的也算。 */
  hasChanges: boolean;
  canUndo: boolean;
  canRedo: boolean;
  /** 等待排队的草稿写入数（>0 时不得保存）。 */
  pending: number;
  /** 等排空队列（保存前调用）。 */
  flush: () => Promise<void>;
  /** 丢弃草稿：删后端草稿，再 open（后端按版本重新种子）。 */
  discard: () => Promise<void>;
  /** 保存草稿为新版本：先排空队列，再交后端保存入口落版本，成功后切到新版本的草稿。 */
  saveVersion: (composite: ArrayBuffer) => Promise<ScreenVersionSaveResult>;
  /** 清掉一份草稿（序列帧保存成功后）；at 缺省 = 当前草稿键。 */
  clearDraft: (at?: LayerDraftScope) => Promise<void>;
}

/** 编辑器形态的 url（草稿像素块直链）。 */
function toLiveUrl(url: string, scope: LayerDraftScope): string {
  const hash = draftBlobHashOfRef(url);
  return hash ? draftBlobFetchUrl(scope, hash) : url;
}

/** 存储形态的 url（草稿像素块直链 → draft-blob:<hash>，其余原样）。 */
function toStoreUrl(url: string): string {
  const hash = draftBlobHashOfFetchUrl(url);
  return hash ? draftBlobRef(hash) : url;
}

/** 能直接落草稿的 url（资产直链 / 草稿直链）；blob:、draft://、空串都是会话内产物，需要上传。 */
function isPersistentUrl(url: string | undefined): boolean {
  return !!url && !url.startsWith("blob:") && !url.startsWith("draft://") && !url.startsWith("data:");
}

function cloneCanvas(src: HTMLCanvasElement): HTMLCanvasElement {
  const c = document.createElement("canvas");
  c.width = src.width;
  c.height = src.height;
  c.getContext("2d")?.drawImage(src, 0, 0);
  return c;
}

/** 一条提交动了哪些层的像素（位图 / 蒙版）：像素条目显式给出；结构条目比对前后缓冲表的画布身份。 */
function dirtyOf(entry: UndoEntry): { base: string[]; mask: string[] } {
  if (entry.kind === "pixels") {
    return entry.target === "mask" ? { base: [], mask: [entry.layerId] } : { base: [entry.layerId], mask: [] };
  }
  if (entry.kind === "state") {
    const diff = (a: ReadonlyMap<string, HTMLCanvasElement>, b: ReadonlyMap<string, HTMLCanvasElement>) => {
      const ids = new Set([...a.keys(), ...b.keys()]);
      return [...ids].filter((id) => a.get(id) !== b.get(id));
    };
    return { base: diff(entry.before.buffers, entry.after.buffers), mask: diff(entry.before.masks, entry.after.masks) };
  }
  return { base: [], mask: [] };
}

/** 会话态的写入 / 比对口径（JSON，键序固定）。 */
function sessionJsonOf(s: LayerDraftSessionLive | undefined): string {
  if (!s) return "";
  const r = s.reference;
  return JSON.stringify({
    reference: r ? { label: r.label, opacity: r.opacity, visible: r.visible, url: r.url } : null,
    guides: s.guides ?? [],
  });
}

function errText(err: unknown): string {
  return String((err as { message?: unknown })?.message ?? err);
}

export function useLayerDraftLifecycle({
  draftScope,
  readOnly = false,
  loop,
  resetSession,
  setNotice,
  session,
  onRestoreSession,
  onLoaded,
  onOpenFailed,
}: {
  /** 草稿键；缺省 = 没有可挂草稿的版本，编辑器只有本地撤销栈。 */
  draftScope?: LayerDraftScope;
  /** 只读演示态（未登录浏览内置演示）：只拉取草稿装载到画布，后续图层/参考线操作走本地内存撤销栈，不往后端推写请求。 */
  readOnly?: boolean;
  loop: EditorLoop;
  /** 丢弃草稿时复位编辑器里随草稿走的会话态（参考图等）。 */
  resetSession: () => void;
  setNotice: (msg: string | null) => void;
  /** 当前会话态快照（参考图 + 参考线）；缺省 = 不持久化会话态。 */
  session?: LayerDraftSessionLive;
  /** 打开草稿后把后端保存的会话态（已转成编辑器形态）交回编辑器恢复。 */
  onRestoreSession?: (s: LayerDraftSessionLive) => void;
  /** 草稿文档装进编辑器之后（首开 / 丢弃 / 切版本）回调：编辑器据此重新适应视窗。 */
  onLoaded?: () => void;
  /** 打开失败（后端不可达 / 404 等）回调：宿主据此收掉装载中状态，编辑器保留本地文档继续可用。 */
  onOpenFailed?: () => void;
}): LayerDraftLifecycle {
  const propKey = draftScopeKeyOf(draftScope);
  /** 保存成功后本端切到的新版本草稿键（与宿主 prop 的键不同时以它为准）。 */
  const [own, setOwn] = useState<{ base: string; scope: LayerDraftScope } | null>(null);
  const activeOwn = own && own.base === propKey ? own : null;
  const effScope = activeOwn ? activeOwn.scope : draftScope;
  const scopeKey = draftScopeKeyOf(effScope);

  const [info, setInfo] = useState<Info>({ cursor: 0, stepCount: 0, revision: 0, pending: 0, hasChanges: false });
  const patchInfo = useCallback((patch: Partial<Info>) => setInfo((prev) => ({ ...prev, ...patch })), []);

  // 最新值通过 ref 读取：排队任务与 sink 方法都是长生命周期闭包。
  const scopeRef = useRef(effScope);
  scopeRef.current = effScope;
  const propKeyRef = useRef(propKey);
  propKeyRef.current = propKey;
  const loopRef = useRef(loop);
  loopRef.current = loop;
  const resetSessionRef = useRef(resetSession);
  resetSessionRef.current = resetSession;
  const setNoticeRef = useRef(setNotice);
  setNoticeRef.current = setNotice;
  const sessionRef = useRef(session);
  sessionRef.current = session;
  const onRestoreRef = useRef(onRestoreSession);
  onRestoreRef.current = onRestoreSession;
  const onLoadedRef = useRef(onLoaded);
  onLoadedRef.current = onLoaded;
  const onOpenFailedRef = useRef(onOpenFailed);
  onOpenFailedRef.current = onOpenFailed;

  /** 代号：换草稿键 / 丢弃时递增，旧代的排队任务与在途回包一律作废。 */
  const genRef = useRef(0);
  /** 草稿已就绪（open 完成且未被换掉）。未就绪时提交不得入草稿（会被装载覆盖）。 */
  const readyRef = useRef(false);
  /** 本端最后确认的草稿 revision（CAS 基准）。 */
  const revRef = useRef(0);
  /** 本端最后确认写入后端的文档（存储形态）：三方合并的 base。 */
  const confirmedRef = useRef<LayerDoc | null>(null);
  /** 本代会话里上传过的像素块引用（存储形态）：layerId → { base, mask }。 */
  const refsRef = useRef(new Map<string, { base?: string; mask?: string }>());
  /** 会话态上传过的自带图：blob url → 草稿像素块引用。 */
  const sessionUploadRef = useRef(new Map<string, string>());
  /** 最近一次写入 / 恢复的会话态 JSON（相同不再写，恢复后不回写）。 */
  const lastSessionJsonRef = useRef("");
  /** 写入队列：所有草稿写入（步 / 撤销 / 重做 / 回源 / 会话）串行执行。 */
  const queueRef = useRef<Promise<void>>(Promise.resolve());
  const pendingRef = useRef(0);

  const enqueue = useCallback(
    (task: () => Promise<void>): Promise<void> => {
      pendingRef.current += 1;
      patchInfo({ pending: pendingRef.current });
      const next = queueRef.current
        .then(task)
        .catch((err: unknown) => {
          clientLog("image.layerEditor", "草稿写入失败", { error: errText(err) }); // i18n-exempt: 发给 clientLog 的日志文本
          setNoticeRef.current(fmt(msg().layerEditor.draft.writeFailed, { detail: errText(err) }));
        })
        .finally(() => {
          pendingRef.current -= 1;
          patchInfo({ pending: pendingRef.current });
        });
      queueRef.current = next;
      return next;
    },
    [patchInfo]
  );

  /** 会话态（后端形态）→ 编辑器形态。 */
  const liveSessionOf = useCallback((s: LayerDraftSession, scope: LayerDraftScope): LayerDraftSessionLive => ({
    reference: s.reference ? { ...s.reference, url: toLiveUrl(s.reference.url, scope) } : undefined,
    guides: s.guides ?? [],
  }), []);

  /** 把后端草稿文档装进编辑器（代号不匹配则丢弃结果）。 */
  const applyDraft = useCallback(
    async (dto: LayerDraftDto, scope: LayerDraftScope, gen: number) => {
      const layers = dto.doc.layers.map((l) => ({
        ...l,
        url: toLiveUrl(l.url, scope),
        maskUrl: l.maskUrl ? toLiveUrl(l.maskUrl, scope) : l.maskUrl,
      }));
      const masks = new Map<string, HTMLCanvasElement>();
      const failed: string[] = [];
      const cur = loopRef.current;
      // 蒙版来源没变的层直接沿用编辑器里的旧蒙版（replaceDoc 按同一判据复用），不必每次重新下载
      const keepMask = maskReusableIds({ prev: cur.docNow(), next: { ...dto.doc, layers }, masks: cur.masks });
      for (const l of layers) {
        if (!l.hasMask || !l.maskUrl || keepMask.has(l.id)) continue;
        try {
          masks.set(l.id, await loadPixelCanvas(l.maskUrl));
        } catch {
          failed.push(l.name);
        }
      }
      if (gen !== genRef.current) return;
      refsRef.current = new Map();
      revRef.current = dto.revision;
      confirmedRef.current = dto.doc;
      // 选中层是工作状态（选层不进草稿步，后端存的 selectedId 是上次落步时的旧值）：回源只换内容，
      // 不把用户当前点的层拉回后端的旧选中（同 keepSelectedLayer 的撤销/重做口径）。
      cur.replaceDoc(keepSelectedLayer({ ...dto.doc, layers }, cur.docNow().selectedId), masks);
      cur.setDraftDepth({ undo: draftUndoDepth(dto.cursor), redo: draftRedoDepth(dto.cursor, dto.stepCount) });
      patchInfo({ cursor: dto.cursor, stepCount: dto.stepCount, revision: dto.revision, hasChanges: dto.hasChanges });
      if (failed.length > 0) setNoticeRef.current(fmt(msg().layerEditor.shared.maskLoadFailed, { detail: failed.join("、") }));
    },
    [patchInfo]
  );

  /** 打开后的会话态恢复：GET 平级的 session（open 只返回 draft）。 */
  const restoreSessionOf = useCallback(
    async (scope: LayerDraftScope, gen: number) => {
      if (!onRestoreRef.current) return;
      const got = await fetchLayerDraft(scope);
      if (gen !== genRef.current || !got.session) return;
      const live = liveSessionOf(got.session, scope);
      lastSessionJsonRef.current = sessionJsonOf(live);
      onRestoreRef.current(live);
    },
    [liveSessionOf]
  );

  /** 存储形态的文档：每层 url / maskUrl 取本代已上传的引用（若有），否则换成存储形态。 */
  const storeDocOf = useCallback((doc: LayerDoc): LayerDoc => {
    const up = refsRef.current;
    return {
      ...doc,
      layers: doc.layers.map((l) => {
        const u = up.get(l.id);
        return {
          ...l,
          url: u?.base ?? toStoreUrl(l.url),
          maskUrl: l.hasMask ? (u?.mask ?? (l.maskUrl ? toStoreUrl(l.maskUrl) : undefined)) : l.maskUrl,
        };
      }),
    };
  }, []);

  /* ===== 打开（草稿键变化即重开） ===== */

  useEffect(() => {
    const scope = scopeRef.current;
    const gen = ++genRef.current;
    readyRef.current = false;
    if (!scope) {
      loopRef.current.attachDraftHistory(null);
      return;
    }
    loopRef.current.attachDraftHistory(readOnly ? null : sinkRef.current);
    void (async () => {
      try {
        const dto = await openLayerDraft(scope);
        if (gen !== genRef.current) return;
        await applyDraft(dto, scope, gen);
        if (gen !== genRef.current) return;
        onLoadedRef.current?.();
        await restoreSessionOf(scope, gen);
        if (gen === genRef.current) readyRef.current = true;
      } catch (err) {
        clientLog("image.layerEditor", "草稿打开失败", { scope: scopeKey, error: errText(err) }); // i18n-exempt: 发给 clientLog 的日志文本
        if (gen === genRef.current) {
          setNoticeRef.current(fmt(msg().layerEditor.draft.openFailed, { detail: errText(err) }));
          onOpenFailedRef.current?.();
        }
      }
    })();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [scopeKey]);

  /* ===== 提交 → 一步 ===== */

  const runStep = useCallback(
    async (job: StepJob) => {
      if (job.gen !== genRef.current) return;
      const scope = scopeRef.current;
      if (!scope) return;
      for (const [id, canvas] of job.base) {
        const ref = await putLayerDraftBlob(scope, bytesToBase64(await canvasToPngBytes(canvas)));
        refsRef.current.set(id, { ...refsRef.current.get(id), base: ref });
      }
      for (const [id, canvas] of job.mask) {
        const ref = await putLayerDraftBlob(scope, bytesToBase64(await canvasToPngBytes(canvas)));
        refsRef.current.set(id, { ...refsRef.current.get(id), mask: ref });
      }
      if (job.gen !== genRef.current) return;
      const localDoc = storeDocOf(job.doc);
      let docToSend = localDoc;
      let expected = revRef.current;
      let merged = false;
      for (let attempt = 0; attempt < 3; attempt += 1) {
        try {
          const res = await stepLayerDraft(scope, {
            expectedRevision: expected,
            actor: "user",
            label: job.label,
            docAfter: docToSend,
          });
          confirmedRef.current = docToSend;
          revRef.current = res.draft.revision;
          // 本地备份（fire-and-forget）：后端落步成功后顺手写一份到 IndexedDB，
          // 容器重启 / 后端不可达时浏览器里还有底（后端仍是权威，本地只是缓存）。
          void putDoc(scope.screenId, scope.versionKey, docToSend).catch(() => {});
          patchInfo({
            cursor: res.draft.cursor,
            stepCount: res.draft.stepCount,
            revision: res.draft.revision,
            hasChanges: res.draft.hasChanges,
          });
          loopRef.current.setDraftDepth({
            undo: draftUndoDepth(res.draft.cursor),
            redo: draftRedoDepth(res.draft.cursor, res.draft.stepCount),
          });
          // 合并过的那一步：编辑器改回后端合并后的文档，别人的图层才会在画面上出现
          if (merged && job.gen === genRef.current) await applyDraft(res.draft, scope, job.gen);
          return;
        } catch (err) {
          if (!(err instanceof LayerDraftConflictError)) throw err;
          const got = await fetchLayerDraft(scope);
          const fresh = got.draft;
          if (!fresh || job.gen !== genRef.current) return;
          const m = mergeStepDoc(confirmedRef.current ?? fresh.doc, localDoc, fresh.doc);
          docToSend = m.doc;
          expected = fresh.revision;
          merged = true;
          setNoticeRef.current(
            m.conflicts.length > 0
              ? fmt(msg().layerEditor.draft.mergedBothSides, { names: m.conflicts.join("、") })
              : msg().layerEditor.draft.mergedOther
          );
        }
      }
      // 连续三次冲突：放弃这一步，回到后端最新状态
      const got = await fetchLayerDraft(scope);
      setNoticeRef.current(msg().layerEditor.draft.conflictsGiveUp);
      if (got.draft && job.gen === genRef.current) await applyDraft(got.draft, scope, job.gen);
    },
    [applyDraft, patchInfo, storeDocOf]
  );

  const sinkRef = useRef<DraftHistorySink | null>(null);
  if (sinkRef.current === null) {
    sinkRef.current = {
      record: (entry) => {
        const scope = scopeRef.current;
        if (!scope) return false;
        if (!readyRef.current) {
          setNoticeRef.current(msg().layerEditor.draft.stillLoading);
          return false;
        }
        const cur = loopRef.current;
        const dirty = dirtyOf(entry);
        const doc = cur.docNow();
        // 安全网：会话内新生成、还没上传过的像素（url 非持久）也要上传，否则草稿里是空引用。
        for (const l of doc.layers) {
          if (cur.buffers.has(l.id) && !refsRef.current.get(l.id)?.base && !isPersistentUrl(l.url) && !dirty.base.includes(l.id)) dirty.base.push(l.id);
          if (l.hasMask && cur.masks.has(l.id) && !refsRef.current.get(l.id)?.mask && !isPersistentUrl(l.maskUrl) && !dirty.mask.includes(l.id)) dirty.mask.push(l.id);
        }
        const base = new Map<string, HTMLCanvasElement>();
        for (const id of dirty.base) {
          const c = cur.buffers.get(id);
          if (c) base.set(id, cloneCanvas(c));
        }
        const mask = new Map<string, HTMLCanvasElement>();
        for (const id of dirty.mask) {
          const c = cur.masks.get(id);
          if (c) mask.set(id, cloneCanvas(c));
        }
        const gen = genRef.current;
        void enqueue(() => runStep({ gen, label: historyLabelOf(entry), doc, base, mask }));
        return true;
      },
      undo: () => {
        const gen = genRef.current;
        void enqueue(async () => {
          const scope = scopeRef.current;
          if (!scope || gen !== genRef.current) return;
          const res: LayerDraftMutation = await undoLayerDraft(scope);
          if (res.changed) await applyDraft(res.draft, scope, gen);
        });
      },
      view: (patch) => {
        const scope = scopeRef.current;
        if (!scope) return;
        if (!readyRef.current) {
          setNoticeRef.current(msg().layerEditor.draft.stillLoading);
          return;
        }
        const gen = genRef.current;
        void enqueue(async () => {
          if (gen !== genRef.current) return;
          const res = await setLayerDraftView(scope, patch);
          if (gen !== genRef.current) return;
          patchInfo({ hasChanges: res.draft.hasChanges });
          // 视图标记不进步。revision 恰好只跳了本次这一格 = 期间无人写入：CAS 基准与合并基线随之前进。
          // 跳了不止一格 = 别处（agent）也写过：基准保持旧值，下一步 CAS 必然 409，走三方合并把对方的改动并进来
          // （若直接前进基准，排队中的旧步会以新 revision 覆盖掉对方的图层）；SSE 回源负责刷新画面。
          if (res.draft.revision === revRef.current + 1) {
            revRef.current = res.draft.revision;
            confirmedRef.current = res.draft.doc;
          }
        });
      },
      redo: () => {
        const gen = genRef.current;
        void enqueue(async () => {
          const scope = scopeRef.current;
          if (!scope || gen !== genRef.current) return;
          const res: LayerDraftMutation = await redoLayerDraft(scope);
          if (res.changed) await applyDraft(res.draft, scope, gen);
        });
      },
    };
  }

  /* ===== 会话态写入（参考图 / 参考线）：防抖，不推进 revision、不产生操作栈步 ===== */

  const sessionJson = sessionJsonOf(session);
  useEffect(() => {
    if (!scopeKey || !sessionJson || readOnly) return;
    const timer = window.setTimeout(() => {
      if (!readyRef.current || sessionJson === lastSessionJsonRef.current) return;
      lastSessionJsonRef.current = sessionJson;
      const snap = sessionRef.current;
      const scope = scopeRef.current;
      if (!snap || !scope) return;
      const gen = genRef.current;
      void enqueue(async () => {
        if (gen !== genRef.current) return;
        let reference: LayerDraftSession["reference"];
        const r = snap.reference;
        if (r) {
          let url: string | null = r.url;
          if (r.url.startsWith("blob:")) {
            const cached = sessionUploadRef.current.get(r.url);
            if (cached) url = cached;
            else if (r.blob) {
              const ref = await putLayerDraftBlob(scope, bytesToBase64(await r.blob.arrayBuffer()));
              sessionUploadRef.current.set(r.url, ref);
              url = ref;
            } else url = null; // 没有字节的会话内图无法落盘，跳过这一项
          }
          if (url) reference = { label: r.label, opacity: r.opacity, visible: r.visible, url: toStoreUrl(url) };
        }
        await setLayerDraftSession(scope, { reference, guides: snap.guides ?? [] });
      });
    }, 800);
    return () => window.clearTimeout(timer);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [sessionJson, scopeKey]);

  /* ===== agent 写入 / 其它端写入：SSE drafts → 排队回源 ===== */

  useServerEvents((ev) => {
    const scope = scopeRef.current;
    if (!scope) return;
    if (ev.scope === "reset" || (ev.scope === "drafts" && ev.screenId === scope.screenId)) {
      const gen = genRef.current;
      void enqueue(async () => {
        const s = scopeRef.current;
        if (!s || gen !== genRef.current || !readyRef.current) return;
        // 自己已确认过的 revision（步 / 视图标记的回声）不回源：拖眼睛一次会连发多条，逐条回源没有意义
        if (ev.scope === "drafts" && typeof ev.rev === "number" && ev.rev <= revRef.current) return;
        const got = await fetchLayerDraft(s);
        if (gen !== genRef.current || !got.draft) return;
        if (got.draft.revision === revRef.current) return; // 自己的回声：不重载
        await applyDraft(got.draft, s, gen);
        setNoticeRef.current(msg().layerEditor.draft.updatedElsewhere);
      });
    }
  });

  /* ===== 对外动作 ===== */

  const flush = useCallback(() => queueRef.current, []);

  const discard = useCallback(async () => {
    const scope = scopeRef.current;
    if (!scope) return;
    const gen = ++genRef.current;
    readyRef.current = false;
    try {
      await deleteLayerDraft(scope);
    } catch (err) {
      clientLog("image.layerEditor", "丢弃草稿失败", { scope: scopeKey, error: errText(err) }); // i18n-exempt: 发给 clientLog 的日志文本
    }
    resetSessionRef.current();
    const dto = await openLayerDraft(scope);
    if (gen !== genRef.current) return;
    await applyDraft(dto, scope, gen);
    if (gen !== genRef.current) return;
    onLoadedRef.current?.();
    readyRef.current = true;
    setNoticeRef.current(msg().layerEditor.draft.discarded);
  }, [applyDraft, scopeKey]);

  const saveVersion = useCallback(
    async (composite: ArrayBuffer) => {
      await queueRef.current;
      const scope = scopeRef.current;
      if (!scope) throw new Error(msg().layerEditor.draft.noScope);
      const res = await saveScreenVersion(scope, { compositePngBase64: bytesToBase64(composite) });
      if (res.noChange) return res;
      // 草稿键用**版本身份**（versionKey），不是那一版的图哈希 variantId：
      // 版本装的是整份多层结构，两张同图不同结构的版本必须能分别挂草稿（2026-11-13）。
      if (!res.versionKey) throw new Error(msg().layerEditor.draft.versionIdMissing);
      // 草稿已由后端删除：本端切到新版本的草稿键，重开时后端按新版本生成种子
      readyRef.current = false;
      refsRef.current = new Map();
      confirmedRef.current = null;
      lastSessionJsonRef.current = "";
      patchInfo({ cursor: 0, stepCount: 0, revision: 0, hasChanges: false });
      setOwn({ base: propKeyRef.current, scope: { ...scope, versionKey: res.versionKey } });
      return res;
    },
    [patchInfo]
  );

  /**
   * 清掉一份草稿（序列帧保存成功后）。先排空在途写入再删；若当前键仍是这一份（帧身份未变），
   * 就重开一份（后端按该帧图重新种子）。
   */
  const clearDraft = useCallback(
    async (at?: LayerDraftScope) => {
      const scope = at ?? scopeRef.current;
      if (!scope) return;
      await queueRef.current;
      const gen = ++genRef.current;
      readyRef.current = false;
      try {
        await deleteLayerDraft(scope);
      } catch (err) {
        clientLog("image.layerEditor", "清除草稿失败", { scope: draftScopeKeyOf(scope), error: errText(err) }); // i18n-exempt: 发给 clientLog 的日志文本
      }
      refsRef.current = new Map();
      confirmedRef.current = null;
      lastSessionJsonRef.current = "";
      patchInfo({ cursor: 0, stepCount: 0, revision: 0, hasChanges: false });
      if (draftScopeKeyOf(scopeRef.current) === draftScopeKeyOf(scope)) {
        const dto = await openLayerDraft(scope);
        if (gen !== genRef.current) return;
        await applyDraft(dto, scope, gen);
        if (gen === genRef.current) readyRef.current = true;
      }
    },
    [applyDraft, patchInfo]
  );

  // 卸载时摘掉撤销栈接收端
  useEffect(() => () => loopRef.current.attachDraftHistory(null), []);

  return {
    hasChanges: info.hasChanges || info.pending > 0,
    canUndo: draftUndoDepth(info.cursor) > 0,
    canRedo: draftRedoDepth(info.cursor, info.stepCount) > 0,
    pending: info.pending,
    flush,
    discard,
    saveVersion,
    clearDraft,
  };
}
