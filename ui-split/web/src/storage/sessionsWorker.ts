/**
 * 在 Worker 里把一界面的旧会话行拼成 sessions.json Blob（剥离看图附图）。主线程只搬运 Blob 引用，不解析。
 */
export function buildSessionsBlobInWorker(rows: ReadonlyArray<object>): Promise<Blob> {
  return new Promise((resolve, reject) => {
    const worker = new Worker(new URL("./sessions.worker.ts", import.meta.url), { type: "module" });
    worker.onmessage = (ev: MessageEvent<Blob>) => {
      worker.terminate();
      resolve(ev.data);
    };
    worker.onerror = (ev: ErrorEvent) => {
      worker.terminate();
      reject(new Error(ev.message || "sessions worker failed"));
    };
    worker.postMessage(rows);
  });
}
