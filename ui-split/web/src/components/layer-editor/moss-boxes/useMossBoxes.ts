import { useCallback, useEffect, useRef, useState } from "react";
import { ApiError, clientLog, fetchScreen, saveScreenLayout } from "../../../api";
import {
  parseLayoutDoc,
  type LayoutDoc,
  type LayoutItem,
  type LayoutLabel,
  type LayoutRect,
} from "../../../image/mossJson";
import { useServerEvents } from "../../../hooks/useServerEvents";
import { addBox, moveBoxLayer, patchBox, removeBox } from "./mossBoxModel";
import { readOverlayVisible, writeOverlayVisible } from "../overlayVisibility";
import type { UndoEntry } from "../useEditorLoop";
import { msg } from "../../../i18n/messages";

/** 连续改动（拖动/方向键微调）合并成一次落库的静默时长。 */
const SAVE_DEBOUNCE_MS = 300;

/** 两份版面内容是否相同（撤销条目 before===after 即无效条目，入栈前据此拦下）。 */
function sameLayout(a: LayoutDoc, b: LayoutDoc): boolean {
  return JSON.stringify(a) === JSON.stringify(b);
}

/**
 * MOSS 版面框的状态（编辑器侧）。权威态在后端 `screens.layout_json`：
 * - 读：`fetchScreen`；后端 `scope=screens` 事件到来时回源重取（不轮询）。
 * - 写：本地先按改动显示（乐观态，免得框弹回旧处），防抖后 `saveScreenLayout` 落库；
 *   有未落库改动时不接受回源（否则会把刚拖的框覆盖回旧值），落库后等事件回源对账。
 * 「显示哪些框 / 选中哪块」是纯界面态，不进后端。
 * 落库失败：`onSaveError` 把后端原因交给编辑器提示条（401 已由 api.ts 统一弹登录，这里不重复）；
 * 随后回源重取，画布回到后端真实版面，不留下与库里不一致的框。
 * 撤销：用户的每次版面改动入编辑器唯一撤销栈（`record`）——离散改动一次一条；文字输入（typeItem/typeDoc）
 * 在失焦（endTyping）时合并成一条。条目的 write 就是 commit（同一条防抖落库路径），agent 改动不经这里、不入栈。
 */
export function useMossBoxes(
  screenId: string | null,
  onSaveError: ((reason: string) => void) | undefined,
  record: (entry: UndoEntry) => void,
  readOnly = false,
) {
  const [doc, setDoc] = useState<LayoutDoc | null>(null);
  const onSaveErrorRef = useRef(onSaveError);
  onSaveErrorRef.current = onSaveError;
  const [showBoxes, setShowBoxesState] = useState(() => readOverlayVisible("moss"));
  const setShowBoxes = useCallback((v: boolean) => {
    writeOverlayVisible("moss", v);
    setShowBoxesState(v);
  }, []);
  const [selected, setSelected] = useState(-1);
  const docRef = useRef<LayoutDoc | null>(null);
  const dirtyRef = useRef(false);
  const timerRef = useRef<number | undefined>(undefined);

  const applyDoc = useCallback((next: LayoutDoc | null) => {
    docRef.current = next;
    setDoc(next);
  }, []);

  const reload = useCallback(
    (id: string) => {
      void fetchScreen(id)
        .then((r) => {
          if (dirtyRef.current) return; // 本地还有未落库改动：等落库后的事件再对账
          const raw = r.screen.layoutJson;
          // 后端 layoutJson 是**原样的 JSON 文本**（screens.layout_json 字符串）；只有对象时才需要序列化。
          const parsed = raw == null ? null : parseLayoutDoc(typeof raw === "string" ? raw : JSON.stringify(raw));
          applyDoc(parsed?.parsed && !parsed.parsed.foreign ? parsed.parsed.doc : null);
        })
        .catch((err: unknown) => {
          clientLog("mossBoxes", "layout load failed", { screenId: id, error: String((err as Error)?.message ?? err) }); // i18n-exempt: 日志文本
        });
    },
    [applyDoc],
  );

  useEffect(() => {
    setSelected(-1);
    applyDoc(null);
    if (screenId) reload(screenId);
  }, [screenId, reload, applyDoc]);

  useServerEvents((ev) => {
    if (!screenId) return;
    if (ev.scope === "reset") return void reload(screenId);
    if (ev.scope !== "screens") return;
    if (ev.screenId != null && ev.screenId !== screenId) return;
    reload(screenId);
  });

  /** 本地改动：立即显示，防抖落库。 */
  const commit = useCallback(
    (next: LayoutDoc) => {
      applyDoc(next);
      if (!screenId || readOnly) return;
      dirtyRef.current = true;
      window.clearTimeout(timerRef.current);
      timerRef.current = window.setTimeout(() => {
        const toSave = docRef.current;
        if (!toSave) return;
        saveScreenLayout(screenId, toSave)
          .catch((err: unknown) => {
            const reason = String((err as Error)?.message ?? err);
            clientLog("mossBoxes", "layout save failed", { screenId, error: reason }); // i18n-exempt: 日志文本
            if (!(err instanceof ApiError && err.status === 401)) onSaveErrorRef.current?.(reason);
            reload(screenId);
          })
          .finally(() => {
            dirtyRef.current = false;
          });
      }, SAVE_DEBOUNCE_MS);
    },
    [applyDoc, readOnly, reload, screenId],
  );

  // 撤销条目的回写走最新的 commit（不捕获旧闭包：版面切换后仍写到当前版面）
  const commitRef = useRef(commit);
  commitRef.current = commit;

  /**
   * 离散改动入栈：before 取提交前的文档，落库仍走 commit（唯一保存路径）；撤销 = 把 before 经 commit 写回。
   * label 是菜单里显示的动作名。
   */
  const editDoc = useCallback(
    (next: LayoutDoc, label: string) => {
      const before = docRef.current;
      if (!before) return;
      // 无实质改动（零位移的点按、被画布边钳住的拖动）不是一次编辑：不落库、不入栈，
      // 否则会留下 before===after 的空撤销条目，Ctrl+Z 先撤到它、看上去「撤销没反应」。
      if (sameLayout(before, next)) return;
      commit(next);
      record({ kind: "moss", label, before, after: next, write: (doc) => commitRef.current(doc) });
    },
    [commit, record],
  );

  /** 文字输入：同一段输入只在第一个字符前记下 before，失焦 endTyping 时合成一条。 */
  const typingRef = useRef<{ before: LayoutDoc; label: string } | null>(null);
  const typeDocState = useCallback(
    (next: LayoutDoc, label: string) => {
      if (!typingRef.current && docRef.current) typingRef.current = { before: docRef.current, label };
      commit(next);
    },
    [commit],
  );
  const endTyping = useCallback(() => {
    const t = typingRef.current;
    typingRef.current = null;
    const after = docRef.current;
    if (t && after && !sameLayout(t.before, after)) {
      record({ kind: "moss", label: t.label, before: t.before, after, write: (doc) => commitRef.current(doc) });
    }
  }, [record]);

  /** 整图字段（summary.caption / style）：style 是离散选择（入栈），caption 是文字输入（失焦入栈）。 */
  const patchDoc = useCallback(
    (patch: Partial<LayoutDoc>) => {
      if (docRef.current) editDoc({ ...docRef.current, ...patch }, msg().layerEditor.boxHistory.mossWhole);
    },
    [editDoc],
  );
  const typeDoc = useCallback(
    (patch: Partial<LayoutDoc>) => {
      if (docRef.current) typeDocState({ ...docRef.current, ...patch }, msg().layerEditor.boxHistory.mossWhole);
    },
    [typeDocState],
  );

  /** 画布拖动（松手一次）与方向键微调：一次改动一条。 */
  const setItems = useCallback(
    (items: LayoutItem[]) => {
      if (docRef.current) editDoc({ ...docRef.current, items }, msg().layerEditor.boxHistory.mossMove);
    },
    [editDoc],
  );

  /** 框内文字 / 外观输入（逐键）：失焦入栈。 */
  const typeItem = useCallback(
    (index: number, patch: Partial<Omit<LayoutItem, "id">>) => {
      if (docRef.current) typeDocState(patchBox(docRef.current, index, patch), msg().layerEditor.boxHistory.mossEdit);
    },
    [typeDocState],
  );

  /** 类型按钮等离散字段改动。 */
  const patchItem = useCallback(
    (index: number, patch: Partial<Omit<LayoutItem, "id">>) => {
      if (docRef.current) editDoc(patchBox(docRef.current, index, patch), msg().layerEditor.boxHistory.mossEdit);
    },
    [editDoc],
  );

  const addItem = useCallback(
    (label: LayoutLabel, rect?: LayoutRect) => {
      if (!docRef.current) return;
      const r = addBox(docRef.current, label, rect);
      editDoc(r.doc, msg().layerEditor.boxHistory.mossAdd);
      setSelected(r.index);
    },
    [editDoc],
  );

  const removeItem = useCallback(
    (index: number) => {
      if (!docRef.current) return;
      editDoc(removeBox(docRef.current, index), msg().layerEditor.boxHistory.mossRemove);
      setSelected(-1);
    },
    [editDoc],
  );

  const moveLayer = useCallback(
    (dir: -1 | 1) => {
      if (!docRef.current || selected < 0) return;
      const r = moveBoxLayer(docRef.current, selected, dir);
      if (r.doc !== docRef.current) editDoc(r.doc, msg().layerEditor.boxHistory.mossLayer);
      setSelected(r.index);
    },
    [editDoc, selected],
  );

  return {
    doc,
    showBoxes,
    setShowBoxes,
    patchDoc,
    selected,
    setSelected,
    setItems,
    patchItem,
    typeItem,
    typeDoc,
    endTyping,
    addItem,
    removeItem,
    moveLayer,
  };
}

export type MossBoxesState = ReturnType<typeof useMossBoxes>;
