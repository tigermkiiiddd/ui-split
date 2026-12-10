import { describe, expect, it } from "vitest";
import type { ModelCapabilities, ProviderModel, ProvidersResponse } from "../types";
import { resolvedTaskModel } from "./modelTasks";

const cropRange = { min: 1, max: 3, step: 0.1 };

function model(id: string, adapter: string, caps: Partial<ModelCapabilities>): ProviderModel {
  return { id, displayName: id, type: "image", adapter, capabilities: caps as ModelCapabilities };
}

/** 本地 ComfyUI 与魔搭两条都声明 remove_split（拆图通道闸由后端决定用哪条）。 */
function mockedResponse(resolvedRoles: ProvidersResponse["resolvedRoles"]): ProvidersResponse {
  return {
    providers: [
      {
        providerId: "comfyui_local",
        displayName: "本地",
        baseUrl: "",
        keyEnvVar: "",
        hasKey: false,
        models: [model("local-remove", "comfyui_image", { tasks: ["remove_split"] })],
      },
      {
        providerId: "modelscope",
        displayName: "魔搭",
        baseUrl: "",
        keyEnvVar: "",
        hasKey: true,
        models: [
          model("ms-qwen21-turbo-remove", "modelscope_image_task", {
            tasks: ["remove_split"],
            cropExpandRange: cropRange,
          }),
        ],
      },
    ],
    adapters: { image: [], imageTask: [], video: [], text: [], audio: [] },
    defaults: null,
    resolvedRoles,
  } as unknown as ProvidersResponse;
}

describe("resolvedTaskModel（任务角色按后端解析结果找模型，不自己挑）", () => {
  it("云端通道：后端解析到魔搭条目 → 拿到它的 cropExpandRange（面板显示外扩滑条）", () => {
    const resp = mockedResponse({ remove_split: { providerId: "modelscope", modelId: "ms-qwen21-turbo-remove" } });
    const hit = resolvedTaskModel(resp, "remove_split");
    expect(hit?.providerId).toBe("modelscope");
    expect(hit?.model.id).toBe("ms-qwen21-turbo-remove");
    expect(hit?.model.capabilities.cropExpandRange).toEqual(cropRange);
  });

  it("后端没解析出该角色（缺省）→ null，即使前端列表里有多个声明者也不挑", () => {
    expect(resolvedTaskModel(mockedResponse({}), "remove_split")).toBeNull();
  });

  it("未加载 → null", () => {
    expect(resolvedTaskModel(null, "remove_split")).toBeNull();
  });

  it("解析表指向的模型已不在列表里 → null（不兜底）", () => {
    const resp = mockedResponse({ remove_split: { providerId: "modelscope", modelId: "gone" } });
    expect(resolvedTaskModel(resp, "remove_split")).toBeNull();
  });
});
