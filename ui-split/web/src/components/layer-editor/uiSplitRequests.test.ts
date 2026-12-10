import { beforeEach, describe, expect, it, vi } from "vitest";

const apiMock = vi.fn();
vi.mock("../../api", () => ({ api: (...args: unknown[]) => apiMock(...args) }));

type Deferred<T> = { promise: Promise<T>; resolve: (v: T) => void };
function deferred<T>(): Deferred<T> {
  let resolve!: (v: T) => void;
  const promise = new Promise<T>((r) => {
    resolve = r;
  });
  return { promise, resolve };
}

const flush = () => new Promise((r) => setTimeout(r, 0));

describe("拆 UI 回源请求合流", () => {
  beforeEach(async () => {
    apiMock.mockReset();
    const mod = await import("./uiSplitRequests");
    mod.resetUiSplitRequestsForTest();
  });

  it("同一作业的并发调用共用一次请求（编辑器 + 多个订阅者同时回源只发一次）", async () => {
    const mod = await import("./uiSplitRequests");
    const d = deferred<unknown>();
    apiMock.mockReturnValue(d.promise);
    const a = mod.fetchUiSplitJobDetail("job1");
    const b = mod.fetchUiSplitJobDetail("job1");
    const c = mod.fetchUiSplitJobDetail("job1");
    expect(apiMock).toHaveBeenCalledTimes(1);
    d.resolve({ ok: true, job: { jobId: "job1" } });
    await expect(Promise.all([a, b, c])).resolves.toEqual([{ jobId: "job1" }, { jobId: "job1" }, { jobId: "job1" }]);
  });

  it("在途期间来了新事件：后来的调用排队重发一次，拿到事件之后的结果", async () => {
    const mod = await import("./uiSplitRequests");
    const first = deferred<unknown>();
    const second = deferred<unknown>();
    apiMock.mockReturnValueOnce(first.promise).mockReturnValueOnce(second.promise);
    const a = mod.fetchUiSplitJobDetail("job1");
    mod.noteUiSplitEvent(10);
    const b = mod.fetchUiSplitJobDetail("job1");
    const c = mod.fetchUiSplitJobDetail("job1");
    expect(apiMock).toHaveBeenCalledTimes(1);
    first.resolve({ ok: true, job: { v: "before" } });
    await flush();
    // 排队的两次调用共享同一次重发
    expect(apiMock).toHaveBeenCalledTimes(2);
    second.resolve({ ok: true, job: { v: "after" } });
    await expect(a).resolves.toEqual({ v: "before" });
    await expect(b).resolves.toEqual({ v: "after" });
    await expect(c).resolves.toEqual({ v: "after" });
  });

  it("本端写落库后：写前发出的在途回源不被共享，排队到在途结束后重发（不靠 SSE 回声）", async () => {
    const mod = await import("./uiSplitRequests");
    const beforeWrite = deferred<unknown>();
    const afterWrite = deferred<unknown>();
    apiMock.mockReturnValueOnce(beforeWrite.promise).mockReturnValueOnce(afterWrite.promise);
    const stale = mod.fetchUiSplitJobDetail("job1"); // 写前发出，仍在途
    mod.noteUiSplitWrite(); // 写已落库
    const fresh = mod.fetchUiSplitJobDetail("job1");
    expect(apiMock).toHaveBeenCalledTimes(1); // 不能共享写前那次
    beforeWrite.resolve({ ok: true, job: { v: "before" } });
    await flush();
    expect(apiMock).toHaveBeenCalledTimes(2);
    afterWrite.resolve({ ok: true, job: { v: "after" } });
    await expect(stale).resolves.toEqual({ v: "before" });
    await expect(fresh).resolves.toEqual({ v: "after" });
  });

  it("同一个事件被多个订阅者转发多次，版本只前进一次", async () => {
    const mod = await import("./uiSplitRequests");
    const first = deferred<unknown>();
    apiMock.mockReturnValue(first.promise);
    // 同一事件 seq=7 经三个订阅者转发：版本只前进一次
    mod.noteUiSplitEvent(7);
    mod.noteUiSplitEvent(7);
    mod.noteUiSplitEvent(7);
    const a = mod.fetchUiSplitJobDetail("job1");
    // 事件之后才发出的调用与在途请求同版本，应共用而非排队
    const b = mod.fetchUiSplitJobDetail("job1");
    expect(apiMock).toHaveBeenCalledTimes(1);
    first.resolve({ ok: true, job: { v: 1 } });
    await expect(a).resolves.toEqual({ v: 1 });
    await expect(b).resolves.toEqual({ v: 1 });
  });

  it("不同 URL 互不共用", async () => {
    const mod = await import("./uiSplitRequests");
    apiMock.mockResolvedValue({ ok: true, jobs: [] });
    void mod.fetchUiSplitJobList("scr_1");
    void mod.fetchUiSplitJobList("scr_2");
    expect(apiMock).toHaveBeenCalledTimes(2);
  });

  it("reset 事件即使与上次 seq 相同也强制推进版本，确保在途回源之后重取最新框", async () => {
    const mod = await import("./uiSplitRequests");
    const first = deferred<unknown>();
    const second = deferred<unknown>();
    apiMock.mockReturnValueOnce(first.promise).mockReturnValueOnce(second.promise);
    mod.noteUiSplitEvent(7);
    const a = mod.fetchUiSplitJobDetail("job1");
    mod.noteUiSplitEvent(7, true);
    const b = mod.fetchUiSplitJobDetail("job1");
    expect(apiMock).toHaveBeenCalledTimes(1);
    first.resolve({ ok: true, job: { elements: [] } });
    await flush();
    expect(apiMock).toHaveBeenCalledTimes(2);
    second.resolve({ ok: true, job: { elements: [{ id: "e01" }] } });
    await expect(a).resolves.toEqual({ elements: [] });
    await expect(b).resolves.toEqual({ elements: [{ id: "e01" }] });
  });

  it("只收本界面的 uisplit 事件；reset 全收", async () => {
    const { isUiSplitRefreshEvent } = await import("./uiSplitRequests");
    const base = { scope: "uisplit", screenId: "scr_1" };
    expect(isUiSplitRefreshEvent(base, "scr_1")).toBe(true);
    expect(isUiSplitRefreshEvent({ ...base, screenId: "other" }, "scr_1")).toBe(false);
    expect(isUiSplitRefreshEvent({ ...base, scope: "tasks" }, "scr_1")).toBe(false);
    expect(isUiSplitRefreshEvent({ scope: "reset", screenId: null }, "scr_1")).toBe(true);
  });
});
