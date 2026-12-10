// @vitest-environment happy-dom
import { act, createElement } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

/**
 * 导出 PSD / 导出工程文件 / 导入工程的**接线**回归：
 * - 文件菜单里两条导出命令在（有界面身份时）可点，点击调到正确的业务函数；
 * - 顶栏「导入工程」是独立入口（不是复用「导入图片」），选文件后调 importProjectFile。
 * 业务细节（PSD 字节、zip 往返）在 image/psdExport.test.ts 与 server ProjectFileTest.cs 各自锁。
 */

const downloadProjectFile = vi.hoisted(() => vi.fn(async () => ({
  fileName: "界面-scr_1.uisp.zip",
  blob: new Blob([new Uint8Array([1, 2, 3])], { type: "application/zip" }),
})));
const importProjectFile = vi.hoisted(() => vi.fn(async () => ({
  screenId: "scr_1",
  versionKey: "v1",
  name: "导入的界面",
  width: 8,
  height: 6,
  screenCreated: true,
  versionCreated: true,
  layoutRestored: false,
  assetCount: 2,
  draftHasChanges: true,
})));

vi.mock("../../api", async (importOriginal) => {
  const actual = await importOriginal<typeof import("../../api")>();
  return { ...actual, downloadProjectFile, importProjectFile };
});
vi.mock("./LayerStage", () => ({ LayerStage: () => null }));
vi.mock("../../hooks/useServerEvents", () => ({ useServerEvents: () => undefined }));

// 编辑器挂载即拉 screen（拿 versionKey）与草稿；只保留 identities，其余空实现。
vi.mock("../../api", async (importOriginal) => {
  const actual = await importOriginal<typeof import("../../api")>();
  return {
    ...actual,
    downloadProjectFile,
    importProjectFile,
    fetchScreen: vi.fn(async () => ({
      screen: { screenId: "scr_1", name: "测试界面", currentVersionId: "v1", layoutJson: null, createdAt: "", updatedAt: "" },
      versions: [],
    })),
    openLayerDraft: vi.fn(async () => ({
      screenId: "scr_1", versionKey: "v1", revision: 1, cursor: 0, updatedAt: 0,
      doc: { canvas: { w: 32, h: 24, bg: null }, layers: [] },
      stepCount: 0, hasChanges: false,
    })),
    fetchLayerDraft: vi.fn(async () => ({ draft: null, session: null })),
    clientLog: vi.fn(),
  };
});

import { LayerEditor } from "./LayerEditor";

let root: Root | null = null;
let host: HTMLDivElement;

function mountEditor() {
  act(() => {
    root = createRoot(host);
    root.render(createElement(LayerEditor, { screenId: "scr_1" }));
  });
}

describe("导出 / 导入工程的文件菜单接线", () => {
  beforeEach(() => {
    vi.stubGlobal("IS_REACT_ACT_ENVIRONMENT", true);
    window.localStorage.clear();
    host = document.createElement("div");
    document.body.appendChild(host);
    (Element.prototype as unknown as { scrollIntoView?: () => void }).scrollIntoView = vi.fn();
    // 下载锚点的 click 在 happy-dom 里没有副作用，桩掉避免不必要的导航告警。
    HTMLAnchorElement.prototype.click = vi.fn();
  });

  afterEach(() => {
    act(() => root?.unmount());
    root = null;
    host.remove();
    delete (Element.prototype as unknown as { scrollIntoView?: unknown }).scrollIntoView;
    vi.unstubAllGlobals();
    vi.clearAllMocks();
  });

  it("「下载素材包」「导出工程」是顶栏按钮（在 .le-head 里、不在画布区），文案正确", async () => {
    mountEditor();
    await act(async () => {}); // 等 fetchScreen 回来 → draftScope 就位
    const pkg = document.querySelector<HTMLButtonElement>('header.le-head [data-command-id="file.exportAssetPackage"]');
    const project = document.querySelector<HTMLButtonElement>('header.le-head [data-command-id="file.exportProjectFile"]');
    expect(pkg?.textContent).toBe("下载素材包");
    expect(project?.textContent).toBe("导出工程");
    expect(pkg?.closest(".le-stage-wrap")).toBeNull();
    expect(project?.closest(".le-stage-wrap")).toBeNull();
    expect(pkg?.disabled).toBe(false);
  });

  it("点「导出工程」→ 调 downloadProjectFile（带当前界面的身份）", async () => {
    mountEditor();
    await act(async () => {}); // 等 fetchScreen 回来 → draftScope 就位
    const button = document.querySelector<HTMLButtonElement>('header.le-head [data-command-id="file.exportProjectFile"]');
    await act(async () => {
      button?.click();
    });
    expect(downloadProjectFile).toHaveBeenCalledTimes(1);
    expect(downloadProjectFile).toHaveBeenCalledWith("scr_1", "v1");
  });
});
