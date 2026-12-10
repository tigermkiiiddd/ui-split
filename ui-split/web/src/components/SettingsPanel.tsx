import { useEffect, useMemo, useState } from "react";
import {
  api,
  fetchProviders,
  fetchTempHostUsage,
  invalidateProvidersCache,
  saveUserPrefs,
  type TempHostUsage,
} from "../api";
import type { ModelCapabilities, ModelType, ProviderView } from "../types";
import { TTS_VOICE_LABELS, TTS_VOICE_PRESETS } from "../types";
import { capsForPayload, defaultCaps, defaultKeyEnvVar, type EditableModel } from "../settings/modelCaps";
import {
  defaultTextValueOf,
  settingsGate,
  userPrefsBodyOfDefaultText,
} from "../settings/managedConfig";
import { TEMP_HOST } from "../config/settings";
import { useMessages } from "../i18n/useMessages";
import { fmt, msg, plural } from "../i18n/messages";

/**
 * Provider 设置面板（provider 三层结构：Provider → models[] → 模型级 capabilities）。
 *
 * 后端契约：
 * - GET /api/providers → { providers: [{ providerId, displayName, baseUrl, slbBaseUrl, proxy, keyEnvVar, hasKey,
 *   models: [{ id, displayName, type, adapter, capabilities }] }], adapters: { image, imageTask, video, text, audio } }
 *   （脱敏：永不返回 key 值，只有 hasKey 标志；adapters 清单源自后端注册表，前端不写死）
 *   configManaged=true 时（A9，平台托管）**官方配置**（服务商列表 / 模型 / baseUrl / keyEnvVar）收起，
 *   但「我的 Key」区（BYOK，写会话内存）与用户偏好（默认文本模型 / 内容口径）**照常可用**。
 * - PUT /api/admin/providers → body { providers: [三层结构] }，整体覆盖 providers.json（托管时被后端拒绝，前端也不发）。
 * - POST /api/session/key、DELETE /api/session/key → 本会话的 Key（BYOK 唯一通道；后端内存，不落盘）。
 * - PUT /api/admin/provider-key → body { keyName, keyValue }，写服务器 .env（**只在官方配置可编辑时才出按钮**）。
 * - PUT /api/user-prefs → body { defaults: { text } }，默认文本模型（A10，偏好与模型配置分文件，托管时照常可写）。
 *
 * 门控口径（用户定案 2026-11-29）：「设置按钮的入口只能关他们自己的 byok，官方配置焊死不能改，服务器管」——
 * 官方配置收起 ≠ BYOK 收起：访客必须能填自己的 Key 才有算力，所以「我的 Key」是**独立一节**，
 * 不挂在 provider 卡里面（挂在里面就会随卡一起消失）。判据本身只在 settings/managedConfig.ts。
 *
 * 体验（设计 §2）：配一家服务商只配一次（网址 + Key），模型挂在服务商下面可混挂 image/video/text/audio；
 * 每个模型自己申明 type 和能力，面板按 type 只出相关控件（aspects 点选标签，禁止逗号手敲）。
 * Key 永远不回显：只显示 "已设/未设"；点按钮用 window.prompt 收集后直接写（BYOK 走会话键，托管时也可用）。
 */

/** 列表行稳定 key：与可编辑的 providerId/model.id 脱钩，避免改一字就整块 remount 丢焦点。 */
function newRowKey(): string {
  return `rk_${Date.now().toString(36)}_${Math.random().toString(36).slice(2, 9)}`;
}

/** 编辑态模型 = 后端同形 + 行 key（保存时剥掉）。 */
interface EditableModelRow extends EditableModel {
  rowKey: string;
}

/** 编辑态 Provider = GET 视图（hasKey 是本地标志，保存时剥掉）+ 行 key。 */
interface EditableProvider extends Omit<ProviderView, "models"> {
  rowKey: string;
  models: EditableModelRow[];
}

/** 模型类型文案在 i18n（settingsPanel.typeLabel）。 */
const MODEL_TYPES: ModelType[] = ["image", "video", "text", "audio"];

/** 常见画幅预设（aspects chips 的可点选候选；自定义值也可追加）。 */
const ASPECT_PRESETS = ["1:1", "3:2", "2:3", "4:3", "3:4", "16:9", "9:16"];
const DURATION_PRESETS = [5, 10];

/** 推理档位 chips 的可点选预设（各模型模板口径不一，如本地 Qwen3.8 只认 xhigh；自定义值也可追加）。 */
const REASONING_EFFORT_PRESETS = ["low", "medium", "high", "xhigh"];

function newProvider(seed: number): EditableProvider {
  const id = `prov_${Date.now().toString(36)}_${seed.toString(36)}`;
  return {
    rowKey: newRowKey(),
    providerId: id,
    displayName: msg().panels.settingsPanel.newProviderName,
    baseUrl: "",
    slbBaseUrl: "",
    proxy: "",
    keyEnvVar: defaultKeyEnvVar(id),
    hasKey: false,
    models: [],
  };
}

interface Props {
  onClose: () => void;
}

/**
 * 点选标签编辑器（设计 §2：aspects 等列表字段用 chips，禁止逗号分隔字符串手敲）。
 * presets 里的值点选切换在/不在；自定义值经小输入框追加，已在列表的值可点 ✕ 移除。
 */
function ChipsEditor({
  values,
  presets,
  onChange,
  parse,
  format,
  placeholder,
}: {
  values: string[];
  presets: string[];
  onChange: (next: string[]) => void;
  /** 自定义输入的解析（如数字）；返回 null = 非法输入不追加 */
  parse?: (raw: string) => string | null;
  format?: (v: string) => string;
  placeholder?: string;
}) {
  const m = useMessages().panels;
  const [draft, setDraft] = useState("");
  const toggle = (v: string) =>
    onChange(values.includes(v) ? values.filter((x) => x !== v) : [...values, v]);
  const customs = values.filter((v) => !presets.includes(v));
  const addCustom = () => {
    const raw = draft.trim();
    if (!raw) return;
    const v = parse ? parse(raw) : raw;
    if (v == null || values.includes(v)) return;
    onChange([...values, v]);
    setDraft("");
  };
  return (
    <div className="sp-chips">
      {presets.map((v) => (
        <button
          key={v}
          type="button"
          className={"sp-chip" + (values.includes(v) ? " on" : "")}
          onClick={() => toggle(v)}
        >
          {format ? format(v) : v}
        </button>
      ))}
      {customs.map((v) => (
        <button key={v} type="button" className="sp-chip on" title={m.settingsPanel.clickToRemove} onClick={() => toggle(v)}>
          {format ? format(v) : v} ✕
        </button>
      ))}
      <span className="sp-chip-add">
        <input
          value={draft}
          placeholder={placeholder ?? m.settingsPanel.customPlaceholder}
          onChange={(e) => setDraft(e.target.value)}
          onKeyDown={(e) => {
            if (e.key === "Enter") {
              e.preventDefault();
              addCustom();
            }
          }}
        />
        <button type="button" onClick={addCustom} title={m.settingsPanel.addCustomTitle}>
          +
        </button>
      </span>
    </div>
  );
}

const MIB = 1024 * 1024;

/** 单个模型的能力编辑区：按 type 只出该类型的控件。 */
function ModelCapsEditor({
  model,
  onPatch,
}: {
  model: EditableModelRow;
  onPatch: (patch: Partial<ModelCapabilities>) => void;
}) {
  const m = useMessages().panels;
  const c = model.capabilities;
  if (model.type === "text") {
    return (
      <div className="sp-caps-grid">
        <div className="sp-caps-row">
          <label className="sp-check">
            <input
              type="checkbox"
              checked={!!c.vision}
              onChange={(e) => onPatch({ vision: e.target.checked })}
            />
            {m.settingsPanel.visionLabel}
          </label>
        </div>
        <div className="sp-caps-row">
          <label className="sp-num sp-num-tokens">
            {m.settingsPanel.maxContext}
            <input
              type="number"
              min={0}
              value={c.maxContextTokens ?? 0}
              onChange={(e) => onPatch({ maxContextTokens: Number(e.target.value) || 0 })}
            />
          </label>
          <label className="sp-num sp-num-tokens">
            {m.settingsPanel.maxOutput}
            <input
              type="number"
              min={0}
              value={c.maxOutputTokens ?? 0}
              onChange={(e) => onPatch({ maxOutputTokens: Number(e.target.value) || 0 })}
            />
          </label>
          <span className="muted">{m.settingsPanel.zeroUndeclared}</span>
        </div>
        <div className="sp-caps-row">
          <label className="sp-num">
            {m.settingsPanel.defaultEffort}
            <input
              type="text"
              list="sp-effort-presets"
              value={c.reasoningEffort ?? ""}
              placeholder={m.settingsPanel.effortEmptyPlaceholder}
              onChange={(e) => onPatch({ reasoningEffort: e.target.value })}
            />
          </label>
          <span className="muted">{m.settingsPanel.effortHint}</span>
        </div>
        <div className="sp-caps-row">
          <span className="sp-caps-label">{m.settingsPanel.effortOptions}</span>
          <ChipsEditor
            values={c.reasoningEffortOptions ?? []}
            presets={REASONING_EFFORT_PRESETS}
            onChange={(next) => onPatch({ reasoningEffortOptions: next })}
            placeholder={m.settingsPanel.customEffortPlaceholder}
          />
        </div>
        <div className="sp-caps-row">
          <label className="sp-check">
            <input
              type="checkbox"
              checked={!!c.chatImageTransport?.supportsBase64}
              onChange={(e) =>
                onPatch({
                  chatImageTransport: e.target.checked
                    ? {
                        supportsBase64: true,
                        supportsUpload: true,
                        base64MaxRefs: 4,
                        base64MaxBytesPerRef: 32 * MIB,
                        base64MaxEncodedBytes: 40 * MIB,
                        maxBytesPerRef: 32 * MIB,
                        resizeOversized: false,
                      }
                    : undefined,
                })
              }
            />
            {m.settingsPanel.base64Inline}
          </label>
          <span className="muted">{m.settingsPanel.base64Hint}</span>
        </div>
        {c.chatImageTransport?.supportsBase64 && (
          <>
            <div className="sp-caps-row">
              <label className="sp-num">
                {m.settingsPanel.perImageMiB}
                <input
                  type="number"
                  min={0}
                  value={Math.round((c.chatImageTransport.base64MaxBytesPerRef ?? 0) / MIB)}
                  onChange={(e) => {
                    const bytes = (Number(e.target.value) || 0) * MIB;
                    onPatch({ chatImageTransport: { ...c.chatImageTransport!, base64MaxBytesPerRef: bytes, maxBytesPerRef: bytes } });
                  }}
                />
              </label>
              <label className="sp-num">
                {m.settingsPanel.totalMiB}
                <input
                  type="number"
                  min={0}
                  value={Math.round((c.chatImageTransport.base64MaxEncodedBytes ?? 0) / MIB)}
                  onChange={(e) =>
                    onPatch({ chatImageTransport: { ...c.chatImageTransport!, base64MaxEncodedBytes: (Number(e.target.value) || 0) * MIB } })
                  }
                />
              </label>
              <label className="sp-num">
                {m.settingsPanel.inlineCount}
                <input
                  type="number"
                  min={0}
                  value={c.chatImageTransport.base64MaxRefs ?? 0}
                  onChange={(e) =>
                    onPatch({ chatImageTransport: { ...c.chatImageTransport!, base64MaxRefs: Number(e.target.value) || 0 } })
                  }
                />
              </label>
              <label className="sp-check">
                <input
                  type="checkbox"
                  checked={!!c.chatImageTransport.supportsUpload}
                  onChange={(e) => onPatch({ chatImageTransport: { ...c.chatImageTransport!, supportsUpload: e.target.checked } })}
                />
                {m.settingsPanel.fallbackHost}
              </label>
            </div>
            <div className="sp-caps-row">
              <span className="muted">{m.settingsPanel.perImageNote}</span>
            </div>
          </>
        )}
      </div>
    );
  }
  if (model.type === "audio") {
    return (
      <div className="sp-caps-grid">
        <div className="sp-caps-row">
          <label className="sp-check">
            <input
              type="checkbox"
              checked={!!c.tts}
              onChange={(e) => onPatch({ tts: e.target.checked })}
            />
            {m.settingsPanel.ttsLabel}
          </label>
          <label className="sp-check">
            <input
              type="checkbox"
              checked={!!c.music}
              onChange={(e) => onPatch({ music: e.target.checked })}
            />
            {m.settingsPanel.musicLabel}
          </label>
        </div>
        <div className="sp-caps-row">
          <span className="sp-caps-label">{m.settingsPanel.voices}</span>
          <ChipsEditor
            values={c.voices ?? []}
            presets={TTS_VOICE_PRESETS}
            onChange={(voices) => onPatch({ voices })}
            format={(v) => TTS_VOICE_LABELS[v] ?? v}
            placeholder={m.settingsPanel.voiceIdPlaceholder}
          />
        </div>
        <div className="sp-caps-row">
          <span className="sp-caps-label">{m.settingsPanel.durationsSec}</span>
          <ChipsEditor
            values={(c.durationsSec ?? []).map(String)}
            presets={DURATION_PRESETS.map(String)}
            onChange={(next) => onPatch({ durationsSec: next.map(Number) })}
            parse={(raw) => {
              const n = Number(raw);
              return Number.isFinite(n) && n > 0 ? String(n) : null;
            }}
            format={(v) => `${v}s`}
            placeholder={m.settingsPanel.secondsPlaceholder}
          />
        </div>
      </div>
    );
  }
  return (
    <div className="sp-caps-grid">
      <div className="sp-caps-row">
        <span className="sp-caps-label">aspects</span>
        <ChipsEditor
          values={c.aspects ?? []}
          presets={ASPECT_PRESETS}
          onChange={(aspects) => onPatch({ aspects })}
          placeholder={m.settingsPanel.aspectPlaceholder}
        />
      </div>
      {model.type === "video" && (
        <div className="sp-caps-row">
          <span className="sp-caps-label">{m.settingsPanel.durationsSec}</span>
          <ChipsEditor
            values={(c.durationsSec ?? []).map(String)}
            presets={DURATION_PRESETS.map(String)}
            onChange={(next) => onPatch({ durationsSec: next.map(Number) })}
            parse={(raw) => {
              const n = Number(raw);
              return Number.isFinite(n) && n > 0 ? String(n) : null;
            }}
            format={(v) => `${v}s`}
            placeholder={m.settingsPanel.secondsPlaceholder}
          />
        </div>
      )}
      <div className="sp-caps-row">
        {model.type === "image" && (
          <>
            <label className="sp-check">
              <input
                type="checkbox"
                checked={!!c.textToImage}
                onChange={(e) => onPatch({ textToImage: e.target.checked })}
              />
              {m.settingsPanel.textToImage}
            </label>
            <label className="sp-check">
              <input
                type="checkbox"
                checked={!!c.multiRef}
                onChange={(e) => onPatch({ multiRef: e.target.checked })}
              />
              {m.settingsPanel.multiRef}
            </label>
          </>
        )}
        <label className="sp-check">
          <input
            type="checkbox"
            checked={!!c.singleRef}
            onChange={(e) => onPatch({ singleRef: e.target.checked })}
          />
          {m.settingsPanel.singleRef}
        </label>
        <label className="sp-num">
          maxRefs
          <input
            type="number"
            min={0}
            value={c.maxRefs ?? 1}
            onChange={(e) => onPatch({ maxRefs: Number(e.target.value) || 0 })}
          />
        </label>
        {model.type === "image" && (
          <label className="sp-num">
            maxCandidates
            <input
              type="number"
              min={1}
              value={c.maxCandidates ?? 1}
              onChange={(e) => onPatch({ maxCandidates: Number(e.target.value) || 1 })}
            />
          </label>
        )}
      </div>
      {model.type === "image" && (
        <div className="sp-caps-row">
          <span className="sp-caps-label">sizeOptions</span>
          <ChipsEditor
            values={c.sizeOptions ?? []}
            presets={[]}
            onChange={(sizeOptions) => onPatch({ sizeOptions })}
            placeholder={m.settingsPanel.sizePlaceholder}
          />
        </div>
      )}
    </div>
  );
}

export function SettingsPanel({ onClose }: Props) {
  const m = useMessages().panels;
  const [providers, setProviders] = useState<EditableProvider[]>([]);
  const [adapters, setAdapters] = useState<Record<ModelType, string[]>>({
    image: [],
    video: [],
    text: [],
    audio: [],
  });
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [saving, setSaving] = useState(false);
  const [saveMsg, setSaveMsg] = useState<string | null>(null);
  const [newSeq, setNewSeq] = useState(1);
  /** 每个 provider 的"添加模型"区是否展开（先选 type 再加） */
  const [addingAt, setAddingAt] = useState<number | null>(null);
  /** 自用临时图床 R2 用量（null=未配置或查询失败，静默隐藏） */
  const [tempUsage, setTempUsage] = useState<TempHostUsage | null>(null);
  /** 默认文本模型（"providerId::modelId"；""=未指定）。润色/翻译/反推/反推/Agent 的缺省 LLM：
   * 未指定时这些功能明确报错要求先选，不自动挑列表第一个（选了什么就跑什么）。 */
  const [defaultText, setDefaultText] = useState("");
  /** A9 托管声明（GET /api/providers 的 configManaged）；门控判据只在 settings/managedConfig.ts，这里只读结果。 */
  const [configManaged, setConfigManaged] = useState(false);
  const gate = settingsGate(configManaged);
  /** 内容口径开关（config/agent.json contentDirect，热生效）：true=直写（默认），false=过审。 */
  const [contentDirect, setContentDirect] = useState(true);
  const [contentSwitching, setContentSwitching] = useState(false);

  useEffect(() => {
    let alive = true;
    void fetchTempHostUsage().then((u) => {
      if (alive) setTempUsage(u);
    });
    return () => {
      alive = false;
    };
  }, []);

  // 拉一次三层结构 + adapter 清单（adapter 下拉选项唯一来源，前端不写死）。
  useEffect(() => {
    let alive = true;
    void (async () => {
      setLoading(true);
      setError(null);
      try {
        const r = await fetchProviders();
        if (!alive) return;
        setProviders(
          r.providers.map((p) => ({
            rowKey: newRowKey(),
            providerId: p.providerId,
            displayName: p.displayName,
            baseUrl: p.baseUrl,
            slbBaseUrl: p.slbBaseUrl ?? "",
            proxy: p.proxy,
            keyEnvVar: p.keyEnvVar,
            hasKey: p.hasKey,
            models: p.models.map((m) => ({
              rowKey: newRowKey(),
              id: m.id,
              displayName: m.displayName,
              type: m.type,
              adapter: m.adapter,
              capabilities: { ...m.capabilities },
            })),
          }))
        );
        setAdapters({
          // image 模型可走快通道（image）或任务通道（imageTask），两族都合法。
          image: [...r.adapters.image, ...r.adapters.imageTask],
          video: r.adapters.video,
          text: r.adapters.text,
          audio: r.adapters.audio,
        });
        setDefaultText(defaultTextValueOf(r.defaults));
        setConfigManaged(r.configManaged === true);
        // 内容口径回显（独立于 providers 保存链；读失败静默保留默认直写）
        try {
          const cfg = await api<{ contentDirect?: boolean }>("/api/admin/agent-config");
          if (alive && typeof cfg?.contentDirect === "boolean") setContentDirect(cfg.contentDirect);
        } catch {
          /* 旧后端无此路由：保持默认直写 */
        }
      } catch (e) {
        setError(e instanceof Error ? e.message : String(e));
      } finally {
        if (alive) setLoading(false);
      }
    })();
    return () => {
      alive = false;
    };
  }, []);

  /** 某 type 的 adapter 下拉选项；当前值不在清单里（配置改过）时保留显示，避免静默吞掉。 */
  const adapterOptions = (type: ModelType, current: string): string[] => {
    const list = adapters[type];
    return current && !list.includes(current) ? [...list, current] : list;
  };

  /** 内容口径切换：立即 POST 热生效（独立保存链，不随 Provider 保存按钮）；失败回滚勾选。 */
  const toggleContentDirect = async (next: boolean) => {
    const prev = contentDirect;
    setContentSwitching(true);
    setContentDirect(next);
    try {
      await api("/api/admin/agent-config", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ contentDirect: next }),
      });
      setSaveMsg(next ? m.settingsPanel.contentStrict : m.settingsPanel.contentDirectBack);
    } catch (e) {
      setContentDirect(prev);
      setError(fmt(m.settingsPanel.contentSwitchFailed, { detail: e instanceof Error ? e.message : String(e) }));
    } finally {
      setContentSwitching(false);
    }
  };

  // ── 字段更新 helpers（不可变）──
  const patchProvider = (idx: number, patch: Partial<EditableProvider>) => {
    setProviders((prev) => prev.map((p, i) => (i === idx ? { ...p, ...patch } : p)));
  };
  const patchModel = (pi: number, mi: number, patch: Partial<EditableModelRow>) => {
    setProviders((prev) =>
      prev.map((p, i) =>
        i === pi ? { ...p, models: p.models.map((m, j) => (j === mi ? { ...m, ...patch } : m)) } : p
      )
    );
  };
  const patchCaps = (pi: number, mi: number, patch: Partial<ModelCapabilities>) => {
    setProviders((prev) =>
      prev.map((p, i) =>
        i === pi
          ? {
              ...p,
              models: p.models.map((m, j) =>
                j === mi ? { ...m, capabilities: { ...m.capabilities, ...patch } } : m
              ),
            }
          : p
      )
    );
  };
  /** 加模型：先选 type（addingAt 展开三个类型钮），按 type 给默认能力和该族第一个 adapter。 */
  const addModel = (pi: number, type: ModelType) => {
    setProviders((prev) =>
      prev.map((p, i) =>
        i === pi
          ? {
              ...p,
              models: [
                ...p.models,
                {
                  rowKey: newRowKey(),
                  id: "",
                  displayName: fmt(m.settingsPanel.newModelName, { typeLabel: m.settingsPanel.typeLabel[type] }),
                  type,
                  adapter: adapters[type][0] ?? "",
                  capabilities: defaultCaps(type),
                },
              ],
            }
          : p
      )
    );
    setAddingAt(null);
  };
  const removeModel = (pi: number, mi: number) => {
    setProviders((prev) =>
      prev.map((p, i) => (i === pi ? { ...p, models: p.models.filter((_, j) => j !== mi) } : p))
    );
  };
  const addProvider = () => {
    setProviders((prev) => [...prev, newProvider(newSeq)]);
    setNewSeq((n) => n + 1);
  };
  const removeProvider = (idx: number) => {
    if (!window.confirm(m.settingsPanel.confirmDeleteProvider)) return;
    setProviders((prev) => prev.filter((_, i) => i !== idx));
  };

  // 写服务器 .env（本地单用户的 key 通道）：PUT provider-key（不回显）。
  const setKeyServer = async (idx: number) => {
    const prov = providers[idx];
    if (!prov) return;
    if (!window.confirm(fmt(m.settingsPanel.keyServerConfirm, { envName: prov.keyEnvVar }))) return;
    const keyValue = window.prompt(fmt(m.settingsPanel.promptKey, { name: prov.displayName || prov.providerId }));
    if (keyValue == null) return; // 取消
    if (!keyValue) {
      window.alert(m.settingsPanel.keyEmpty);
      return;
    }
    try {
      await api("/api/admin/provider-key", {
        method: "PUT",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ keyName: prov.keyEnvVar, keyValue }),
      });
      invalidateProvidersCache();
      patchProvider(idx, { hasKey: true });
      setSaveMsg(fmt(m.settingsPanel.keySaved, { envName: prov.keyEnvVar }));
    } catch (e) {
      window.alert(fmt(m.settingsPanel.keyWriteFailed, { detail: e instanceof Error ? e.message : String(e) }));
    }
  };

  // 保存：整体覆盖 providers.json（三层结构；hasKey 是运行时标志，剥掉）
  const save = async () => {
    setSaving(true);
    setSaveMsg(null);
    setError(null);
    // 托管时服务商列表不可编辑：不校验、不发 providers（后端也会拒），只保存默认文本模型。
    for (const p of gate.providerEditable ? providers : []) {
      if (!p.providerId.trim()) {
        setError(m.settingsPanel.providerIdEmpty);
        setSaving(false);
        return;
      }
      for (const model of p.models) {
        if (!model.id.trim()) {
          setError(fmt(m.settingsPanel.modelIdEmpty, { provider: p.displayName || p.providerId }));
          setSaving(false);
          return;
        }
        if (!model.adapter) {
          setError(fmt(m.settingsPanel.adapterMissing, { model: model.displayName || model.id }));
          setSaving(false);
          return;
        }
      }
    }
    const payload = !gate.providerEditable ? [] : providers.map((p) => ({
      providerId: p.providerId,
      displayName: p.displayName,
      baseUrl: p.baseUrl,
      slbBaseUrl: p.slbBaseUrl ?? "",
      proxy: p.proxy,
      // 原样保存：空 = 免鉴权（本地 ComfyUI/Mock 等本地服务商靠这个标记跳过 key 校验）。
      // 禁止在这里补默认 env 名——本地服务商会被误盖成"必须配 key"，提交时直接 400。
      keyEnvVar: p.keyEnvVar,
      models: p.models.map((m) => {
        const known = capsForPayload(m);
        // 保存时保留本前端不认识的能力字段：后端新增能力后，旧页面的保存不得将其剥掉
        // （真实事故：旧页面保存一次，taskModeOptions 等新字段被整体抹掉，下拉全消失）。
        const unknown: Record<string, unknown> = {};
        for (const [k, v] of Object.entries(m.capabilities)) {
          if (!(k in known)) unknown[k] = v;
        }
        return {
          id: m.id,
          displayName: m.displayName,
          type: m.type,
          adapter: m.adapter,
          capabilities: { ...unknown, ...known },
        };
      }),
    }));
    try {
      if (gate.providerEditable) {
        await api("/api/admin/providers", {
          method: "PUT",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({ providers: payload }),
        });
      }
      // 默认文本模型是用户偏好，单独一份：托管时也照常保存。
      await saveUserPrefs(userPrefsBodyOfDefaultText(defaultText));
      invalidateProvidersCache();
      setSaveMsg(gate.providerEditable ? plural(payload.length, m.settingsPanel.savedCount) : m.settingsPanel.managedSaved);
    } catch (e) {
      setError(fmt(m.settingsPanel.saveFailed, { detail: e instanceof Error ? e.message : String(e) }));
    } finally {
      setSaving(false);
    }
  };

  const canSave = useMemo(() => !saving && !loading, [saving, loading]);

  // 全部 type=text 模型（跨 provider），供「默认文本模型」下拉选择。
  const textModelOptions = useMemo(
    () =>
      providers.flatMap((p) =>
        p.models
          .filter((m) => m.type === "text")
          .map((m) => ({
            value: `${p.providerId}::${m.id}`,
            label: `${p.displayName || p.providerId} · ${m.displayName || m.id}`,
          }))
      ),
    [providers]
  );

  return (
    <div className="settings-modal" onClick={onClose}>
      <div className="settings-modal-content" onClick={(e) => e.stopPropagation()}>
        <div className="settings-header">
          <h2>{m.settingsPanel.heading}</h2>
          <button type="button" className="settings-close" onClick={onClose} title={m.settingsPanel.close}>
            ✕
          </button>
        </div>
        {/* 默认推理档输入的建议值（datalist 全局唯一，多个 text 模型编辑区共用） */}
        <datalist id="sp-effort-presets">
          {REASONING_EFFORT_PRESETS.map((v) => (
            <option key={v} value={v} />
          ))}
        </datalist>

        {loading && <div className="muted">{m.settingsPanel.loading}</div>}
        {error && <div className="settings-error">{error}</div>}
        {saveMsg && !error && <div className="settings-ok">{saveMsg}</div>}

        {tempUsage && (
          <div
            className={`temphost-usage${tempUsage.bytes >= TEMP_HOST.quotaBytes * TEMP_HOST.warnRatio ? " warn" : ""}`}
            title={tempUsage.lifecycleNote ?? ""}
          >
            {m.settingsPanel.tempHostUsed}{tempUsage.bytes >= 1024 * 1024 * 1024
              ? `${(tempUsage.bytes / 1024 / 1024 / 1024).toFixed(2)} GB`
              : `${tempUsage.mb.toFixed(1)} MB`}
            {" / "}
            {(TEMP_HOST.quotaBytes / 1024 / 1024 / 1024).toFixed(0)} GB {plural(tempUsage.objects, m.settingsPanel.freeQuota, { objects: tempUsage.objects })}
            {tempUsage.bytes >= TEMP_HOST.quotaBytes * TEMP_HOST.warnRatio && m.settingsPanel.tempHostOver}
          </div>
        )}

        <div className="settings-body">
          {!gate.providerEditable && <div className="muted">{m.settingsPanel.managedNote}</div>}
          <div className="flt-row" style={{ marginBottom: 8 }}>
            <span style={{ flexShrink: 0, fontWeight: 600 }}>{m.settingsPanel.defaultTextLabel}</span>
            <select
              style={{ flex: 1 }}
              title={m.settingsPanel.defaultTextTitle}
              value={defaultText}
              onChange={(e) => setDefaultText(e.target.value)}
              disabled={loading || textModelOptions.length === 0}
            >
              <option value="">
                {textModelOptions.length === 0 ? m.settingsPanel.noTextModels : m.settingsPanel.unspecified}
              </option>
              {textModelOptions.map((o) => (
                <option key={o.value} value={o.value}>
                  {o.label}
                </option>
              ))}
            </select>
          </div>
          <div className="flt-row" style={{ marginBottom: 8 }}>
            <span style={{ flexShrink: 0, fontWeight: 600 }}>{m.settingsPanel.contentLabel}</span>
            <label style={{ display: "flex", alignItems: "center", gap: 6, cursor: "pointer" }}>
              <input
                type="checkbox"
                checked={!contentDirect}
                onChange={(e) => void toggleContentDirect(!e.target.checked)}
                disabled={contentSwitching}
              />
              <span title={m.settingsPanel.contentTitle}>
                {m.settingsPanel.strictLabel}
              </span>
            </label>
          </div>
          {gate.providerEditable && providers.length === 0 && !loading && (
            <div className="muted">{m.settingsPanel.noProviders}</div>
          )}
          {gate.providerEditable && providers.map((p, idx) => (
            <div key={p.rowKey} className="provider-group">
              <div className="provider-group-head">
                <strong>{p.displayName || p.providerId}</strong>
                <button
                  type="button"
                  className="provider-del"
                  onClick={() => removeProvider(idx)}
                  title={m.settingsPanel.deleteProvider}
                >
                  {m.settingsPanel.delete}
                </button>
              </div>

              <label className="sp-field">
                <span>{m.settingsPanel.displayNameLabel}</span>
                <input
                  type="text"
                  value={p.displayName}
                  onChange={(e) => patchProvider(idx, { displayName: e.target.value })}
                />
              </label>

              <label className="sp-field">
                <span>Provider ID</span>
                <input
                  type="text"
                  value={p.providerId}
                  onChange={(e) => patchProvider(idx, { providerId: e.target.value })}
                />
              </label>

              <label className="sp-field">
                <span>Base URL</span>
                <input
                  type="text"
                  value={p.baseUrl}
                  placeholder="https://api.example.com/v1"
                  onChange={(e) => patchProvider(idx, { baseUrl: e.target.value })}
                />
              </label>

              <label className="sp-field">
                <span>{m.settingsPanel.slbLabel}</span>
                <input
                  type="text"
                  value={p.slbBaseUrl ?? ""}
                  placeholder={m.settingsPanel.slbPlaceholder}
                  onChange={(e) => patchProvider(idx, { slbBaseUrl: e.target.value })}
                />
              </label>

              <label className="sp-field">
                <span>{m.settingsPanel.proxyLabel}</span>
                <input
                  type="text"
                  value={p.proxy}
                  placeholder={m.settingsPanel.proxyPlaceholder}
                  onChange={(e) => patchProvider(idx, { proxy: e.target.value })}
                />
              </label>

              <label className="sp-field">
                <span>{m.settingsPanel.keyVarLabel}</span>
                <input
                  type="text"
                  value={p.keyEnvVar}
                  onChange={(e) => patchProvider(idx, { keyEnvVar: e.target.value })}
                />
              </label>

              <div className="sp-key-row">
                <span className={"sp-key-status " + (p.hasKey ? "ok" : "miss")}>
                  {p.hasKey ? m.settingsPanel.keySet : m.settingsPanel.keyMissing}
                </span>
                {/* 写服务器 .env 只在**官方配置可编辑**时才出（托管时它是服务器的事，且后端路由已 403）。
                    这段本来就在 gate.providerEditable 的卡内，这里再显式判一次：判据写明白，
                    以后谁把卡拆出去也不会顺手把这个按钮带走。 */}
                {gate.providerEditable && (
                  <button type="button" onClick={() => void setKeyServer(idx)} title={m.settingsPanel.setKeyServerTitle}>
                    {m.settingsPanel.setKeyServer}
                  </button>
                )}
              </div>

              <div className="sp-section-label">{m.settingsPanel.modelsLabel}</div>
              <div className="sp-models">
                {p.models.map((row, mi) => (
                  <div key={row.rowKey} className="sp-model-block">
                    <div className="sp-model-row">
                      <span className={"sp-type-badge t-" + row.type}>{m.settingsPanel.typeLabel[row.type]}</span>
                      <input
                        type="text"
                        value={row.displayName}
                        placeholder={m.settingsPanel.displayNamePlaceholder}
                        onChange={(e) => patchModel(idx, mi, { displayName: e.target.value })}
                      />
                      <input
                        type="text"
                        value={row.id}
                        placeholder="model id"
                        onChange={(e) => patchModel(idx, mi, { id: e.target.value })}
                      />
                      <button
                        type="button"
                        className="sp-model-del"
                        title={m.settingsPanel.deleteModel}
                        onClick={() => removeModel(idx, mi)}
                      >
                        ✕
                      </button>
                    </div>
                    <div className="sp-model-sub">
                      <label className="sp-field">
                        <span>type</span>
                        <select
                          value={row.type}
                          onChange={(e) => {
                            const type = e.target.value as ModelType;
                            // 换 type = 换能力面：重置为该类型的默认能力和该族第一个 adapter。
                            patchModel(idx, mi, {
                              type,
                              adapter: adapters[type][0] ?? "",
                              capabilities: defaultCaps(type),
                            });
                          }}
                        >
                          {MODEL_TYPES.map((t) => (
                            <option key={t} value={t}>
                              {m.settingsPanel.typeLabel[t]}（{t}）
                            </option>
                          ))}
                        </select>
                      </label>
                      <label className="sp-field">
                        <span>adapter</span>
                        <select
                          value={row.adapter}
                          onChange={(e) => patchModel(idx, mi, { adapter: e.target.value })}
                        >
                          {row.adapter === "" && <option value="">{m.settingsPanel.pickAdapter}</option>}
                          {adapterOptions(row.type, row.adapter).map((a) => (
                            <option key={a} value={a}>
                              {a}
                            </option>
                          ))}
                        </select>
                      </label>
                    </div>
                    <ModelCapsEditor model={row} onPatch={(patch) => patchCaps(idx, mi, patch)} />
                  </div>
                ))}
                {addingAt === idx ? (
                  <div className="sp-add-model-types">
                    <span className="muted">{m.settingsPanel.pickType}</span>
                    {MODEL_TYPES.map((t) => (
                      <button key={t} type="button" className="sp-chip" onClick={() => addModel(idx, t)}>
                        {m.settingsPanel.typeLabel[t]}
                      </button>
                    ))}
                    <button type="button" className="sp-chip" onClick={() => setAddingAt(null)}>
                      {m.settingsPanel.cancel}
                    </button>
                  </div>
                ) : (
                  <button type="button" className="sp-add-model" onClick={() => setAddingAt(idx)}>
                    {m.settingsPanel.addModel}
                  </button>
                )}
              </div>
            </div>
          ))}
        </div>

        <div className="settings-footer">
          {gate.providerEditable && (
            <button type="button" onClick={addProvider}>
              {m.settingsPanel.addProvider}
            </button>
          )}
          <button type="button" className="primary" onClick={() => void save()} disabled={!canSave}>
            {saving ? m.settingsPanel.saving : m.settingsPanel.save}
          </button>
        </div>
      </div>
    </div>
  );
}

export default SettingsPanel;
