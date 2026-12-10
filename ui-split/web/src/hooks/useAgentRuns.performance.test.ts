// @vitest-environment happy-dom
import { act, createElement, Fragment, useRef } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, describe, expect, it } from "vitest";
import { useAgentRunRegistry, useAgentRunState } from "./useAgentRuns";

describe("useAgentRuns 会话级订阅", () => {
  let root: Root | null = null;
  let host: HTMLDivElement | null = null;

  afterEach(() => {
    if (root) act(() => root?.unmount());
    root = null;
    host?.remove();
    host = null;
  });

  it("后台会话 token flush 不唤醒当前会话订阅", async () => {
    let registry: ReturnType<typeof useAgentRunRegistry> | null = null;
    let backgroundText = "";
    let currentRenders = 0;
    function CurrentProbe() {
      useAgentRunState("current");
      const count = useRef(0);
      count.current++;
      currentRenders = count.current;
      return null;
    }
    function BackgroundProbe() {
      backgroundText = useAgentRunState("background")?.streamSteps[0]?.text ?? "";
      return null;
    }
    function RegistryProbe() {
      registry = useAgentRunRegistry();
      return null;
    }
    host = document.createElement("div");
    document.body.appendChild(host);
    root = createRoot(host);
    await act(async () => {
      root!.render(createElement(Fragment, null, createElement(RegistryProbe), createElement(CurrentProbe), createElement(BackgroundProbe)));
    });
    await act(async () => {
      registry!.beginRun("background", "run-bg");
    });
    const afterBeginRenders = currentRenders;
    await act(async () => {
      registry!.applyTokenDelta("background", "run-bg", JSON.stringify({ step: 0, contentDelta: "后台 token" }));
    });
    await act(async () => new Promise((resolve) => setTimeout(resolve, 130)));
    expect(currentRenders).toBe(afterBeginRenders);
    expect(backgroundText).toBe("后台 token");
    registry!.endRun("background");
  });

  it("当前会话 token 只唤醒流式订阅，不唤醒面板控制面", async () => {
    let registry: ReturnType<typeof useAgentRunRegistry> | null = null;
    let registryRenders = 0;
    let streamRenders = 0;
    let streamText = "";
    function RegistryProbe() {
      registry = useAgentRunRegistry();
      registryRenders++;
      return null;
    }
    function StreamProbe() {
      streamText = useAgentRunState("current")?.streamSteps[0]?.text ?? "";
      streamRenders++;
      return null;
    }
    host = document.createElement("div");
    document.body.appendChild(host);
    root = createRoot(host);
    await act(async () => {
      root!.render(createElement(Fragment, null, createElement(RegistryProbe), createElement(StreamProbe)));
    });
    await act(async () => {
      registry!.beginRun("current", "run-current");
    });
    const registryAfterBegin = registryRenders;
    const streamAfterBegin = streamRenders;
    await act(async () => {
      registry!.applyTokenDelta("current", "run-current", JSON.stringify({ step: 0, contentDelta: "当前 token" }));
    });
    await act(async () => new Promise((resolve) => setTimeout(resolve, 130)));
    expect(registryRenders).toBe(registryAfterBegin);
    expect(streamRenders).toBeGreaterThan(streamAfterBegin);
    expect(streamText).toBe("当前 token");
    registry!.endRun("current");
  });
});
