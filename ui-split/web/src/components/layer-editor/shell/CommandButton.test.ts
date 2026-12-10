// @vitest-environment happy-dom
import { act, createElement } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { CommandButton } from "./CommandButton";
import type { CommandDef } from "./contract";

/** 命令的按钮入口：显隐 / 禁用 / 点击 / 文字全部取自命令，自己不判条件。 */

let root: Root | null = null;
let host: HTMLDivElement;

function mount(command: CommandDef, extra: { className?: string; label?: string; title?: string } = {}) {
  act(() => {
    root = createRoot(host);
    root.render(createElement(CommandButton, { command, ...extra }));
  });
}

function button(): HTMLButtonElement | null {
  return host.querySelector("button");
}

function cmd(over: Partial<CommandDef> = {}): CommandDef {
  return { id: "file.save", title: "保存", run: vi.fn(), ...over };
}

describe("CommandButton", () => {
  beforeEach(() => {
    vi.stubGlobal("IS_REACT_ACT_ENVIRONMENT", true);
    host = document.createElement("div");
    document.body.appendChild(host);
  });

  afterEach(() => {
    act(() => root?.unmount());
    root = null;
    host.remove();
    vi.unstubAllGlobals();
  });

  it("显示命令标题，tooltip 取 hint，类名透传", () => {
    mount(cmd({ hint: "原地保存" }), { className: "le-save" });
    expect(button()?.textContent).toBe("保存");
    expect(button()?.title).toBe("原地保存");
    expect(button()?.className).toBe("le-save");
  });

  it("label 覆盖标题（保存中…）", () => {
    mount(cmd(), { label: "保存中…" });
    expect(button()?.textContent).toBe("保存中…");
  });

  it("data-command-id 取命令 id；title 参数覆盖 hint（图标按钮用「标题 + 说明」）", () => {
    mount(cmd({ hint: "原地保存" }), { title: "保存：原地保存" });
    expect(button()?.dataset.commandId).toBe("file.save");
    expect(button()?.title).toBe("保存：原地保存");
  });

  it("勾选型命令带 aria-pressed；普通命令不带", () => {
    mount(cmd({ checked: true }));
    expect(button()?.getAttribute("aria-pressed")).toBe("true");
    act(() => root?.unmount());
    root = null;
    mount(cmd());
    expect(button()?.hasAttribute("aria-pressed")).toBe(false);
  });

  it("命令隐藏 = 不渲染", () => {
    mount(cmd({ hidden: true }));
    expect(button()).toBeNull();
  });

  it("enabled=false = 置灰，点击不执行", () => {
    const command = cmd({ enabled: false });
    mount(command);
    expect(button()?.disabled).toBe(true);
    act(() => button()?.click());
    expect(command.run).not.toHaveBeenCalled();
  });

  it("点击执行命令的 run（不带事件参数）", () => {
    const command = cmd();
    mount(command);
    act(() => button()?.click());
    expect(command.run).toHaveBeenCalledTimes(1);
    expect(vi.mocked(command.run).mock.calls[0]).toEqual([]);
  });
});
