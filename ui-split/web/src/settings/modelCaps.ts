import type { ModelCapabilities, ModelType } from "../types";

/** 编辑态模型（与后端 ProviderModel 同形）。 */
export interface EditableModel {
  id: string;
  displayName: string;
  type: ModelType;
  adapter: string;
  capabilities: ModelCapabilities;
}

/** 新模型的默认能力：按 type 只给该类型有意义的字段。 */
export function defaultCaps(type: ModelType): ModelCapabilities {
  switch (type) {
    case "image":
      return { textToImage: true, singleRef: true, multiRef: false, maxRefs: 1, aspects: ["1:1"], maxCandidates: 1, sizeOptions: [] };
    case "video":
      return { singleRef: true, maxRefs: 1, aspects: ["16:9"], durationsSec: [5] };
    case "text":
      return { vision: false, maxContextTokens: 0, maxOutputTokens: 0, reasoningEffort: "", reasoningEffortOptions: [] };
    case "audio":
      return { tts: true, music: false, voices: [], durationsSec: [] };
  }
}

/** 保存时按 type 只回该类型有意义的能力字段（与后端 CapabilitiesView 口径对齐）。 */
export function capsForPayload(m: EditableModel): ModelCapabilities {
  const c = m.capabilities;
  switch (m.type) {
    case "image":
      return {
        textToImage: !!c.textToImage,
        singleRef: !!c.singleRef,
        multiRef: !!c.multiRef,
        maxRefs: c.maxRefs ?? 1,
        aspects: c.aspects ?? [],
        maxCandidates: c.maxCandidates ?? 1,
        // null/undefined = 无档位概念(如 Midjourney 只吃 aspect_ratio),必须原样往返——
        // 若 ?? [] 会把"无档位"降级成"有档位语义但未枚举",前端面板又显示档位输入。
        sizeOptions: c.sizeOptions,
        supportsExplicitSize: !!c.supportsExplicitSize,
        qualityOptions: c.qualityOptions ?? [],
        outputFormatOptions: c.outputFormatOptions ?? [],
        backgroundOptions: c.backgroundOptions ?? [],
        variantOptions: c.variantOptions ?? [],
        referenceImageTransport: c.referenceImageTransport,
        // 尺寸意图约束原样往返（设置页没有对应编辑控件，但必须不在保存时丢字段）
        sizeMultiple: c.sizeMultiple,
        sizeMinArea: c.sizeMinArea,
        sizeMaxArea: c.sizeMaxArea,
        sizeMinEdge: c.sizeMinEdge,
        sizeMaxEdge: c.sizeMaxEdge,
        sizeTierMode: c.sizeTierMode,
        sizeTierValues: c.sizeTierValues,
      };
    case "video":
      return {
        singleRef: !!c.singleRef,
        maxRefs: c.maxRefs ?? 1,
        aspects: c.aspects ?? [],
        durationsSec: c.durationsSec ?? [],
        supportsAudio: !!c.supportsAudio,
        resolutions: c.resolutions ?? [],
        maxVideoRefs: c.maxVideoRefs ?? 0,
        maxAudioRefs: c.maxAudioRefs ?? 0,
        lastFrame: !!c.lastFrame,
        videoMode: c.videoMode,
        videoModeFamily: c.videoModeFamily,
        refImageSizeOptions: c.refImageSizeOptions,
        audioModeOptions: c.audioModeOptions,
        taskModeOptions: c.taskModeOptions,
        stepsOptions: c.stepsOptions,
        refineStepsOptions: c.refineStepsOptions,
        coarseStepsMax: c.coarseStepsMax,
        twoPassResolutions: c.twoPassResolutions,
        referenceImageTransport: c.referenceImageTransport,
      };
    case "text":
      return {
        vision: !!c.vision,
        maxContextTokens: c.maxContextTokens ?? 0,
        maxOutputTokens: c.maxOutputTokens ?? 0,
        reasoningEffort: c.reasoningEffort ?? "",
        reasoningEffortOptions: c.reasoningEffortOptions ?? [],
        // 聊天附图传输声明原样往返（声明 null/undefined = 未声明走图床旧口径，保存时不得抹掉）
        chatImageTransport: c.chatImageTransport,
      };
    case "audio":
      return {
        tts: !!c.tts,
        music: !!c.music,
        voices: c.voices ?? [],
        durationsSec: c.durationsSec ?? [],
        durationMinSec: c.durationMinSec,
        durationMaxSec: c.durationMaxSec,
      };
  }
}

export function defaultKeyEnvVar(providerId: string): string {
  const slug = providerId.replace(/[^A-Za-z0-9_]/g, "_").toUpperCase();
  return `SPRITE_PIPELINE_KEY_${slug}`;
}
