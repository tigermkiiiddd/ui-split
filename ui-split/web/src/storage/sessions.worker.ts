/// <reference lib="webworker" />
/**
 * 旧会话迁移的 Worker（见 `sessionsWorker.ts`）：会话行 → sessions.json Blob（剥离看图附图）。
 * 大 JSON 的拼接放这里跑，不占用页面主线程。
 */
import { sessionsJsonWithoutImages } from "./sessionImages";

self.onmessage = (ev: MessageEvent<Array<{ screenId?: unknown }>>) => {
  self.postMessage(new Blob([sessionsJsonWithoutImages(ev.data)], { type: "application/json" }));
};
