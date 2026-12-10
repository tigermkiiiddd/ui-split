import { describe, expect, it } from "vitest";
import { switchedDraftScope } from "./draftVersionSwitch";

describe("界面当前版本变化时的草稿切换", () => {
  const loaded = { screenId: "s1", versionKey: "v1" };

  it("当前版本身份变了 → 切到新版本的草稿键", () => {
    expect(switchedDraftScope(loaded, "v2")).toEqual({ screenId: "s1", versionKey: "v2" });
  });

  it("当前版本身份未变 → 不切（不重载）", () => {
    expect(switchedDraftScope(loaded, "v1")).toBeNull();
  });

  it("没有已装载草稿或界面无版本 → 不切", () => {
    expect(switchedDraftScope(undefined, "v2")).toBeNull();
    expect(switchedDraftScope(loaded, null)).toBeNull();
  });
});
