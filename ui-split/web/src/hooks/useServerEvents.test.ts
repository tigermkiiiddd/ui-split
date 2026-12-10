import { describe, expect, it, beforeEach, afterEach, vi } from "vitest";

class FakeES {
  static instances: FakeES[] = [];
  url: string;
  onmessage: ((msg: MessageEvent) => void) | null = null;
  onerror: (() => void) | null = null;
  closed = false;
  constructor(url: string) {
    this.url = url;
    FakeES.instances.push(this);
  }
  close() {
    this.closed = true;
  }
  emit(data: unknown) {
    this.onmessage?.({ data: JSON.stringify(data) } as MessageEvent);
  }
}

describe("subscribeServerEvents fan-out", () => {
  beforeEach(() => {
    FakeES.instances = [];
    // @ts-expect-error test stub
    globalThis.EventSource = function (url: string) {
      return new FakeES(url);
    };
    vi.resetModules();
  });

  afterEach(() => {
    // @ts-expect-error cleanup
    delete globalThis.EventSource;
  });

  it("shares one EventSource and fans out to all subscribers", async () => {
    const { subscribeServerEvents, serverEventSubscriberCount } = await import("./useServerEvents");
    const a: number[] = [];
    const b: number[] = [];

    const off1 = subscribeServerEvents((ev) => a.push(ev.seq));
    expect(serverEventSubscriberCount()).toBe(1);
    expect(FakeES.instances).toHaveLength(1);
    expect(FakeES.instances[0]!.url).toBe("/api/events");

    const off2 = subscribeServerEvents((ev) => b.push(ev.seq));
    expect(serverEventSubscriberCount()).toBe(2);
    expect(FakeES.instances).toHaveLength(1);

    FakeES.instances[0]!.emit({
      seq: 3,
      scope: "tasks",
      screenId: "scr_1",
      taskId: "t1",
    });
    expect(a).toEqual([3]);
    expect(b).toEqual([3]);

    off1();
    expect(serverEventSubscriberCount()).toBe(1);
    expect(FakeES.instances[0]!.closed).toBe(false);

    // 通道与页面同生命周期（2dfe915 设计定稿）：订阅数归零也不拆线——
    // 避免组件切换/重挂载时瞬时零订阅造成的断开-重连循环与后端假"客户端断开"日志。
    off2();
    expect(serverEventSubscriberCount()).toBe(0);
    expect(FakeES.instances[0]!.closed).toBe(false);
  });

  it("reconnects with since after gap when a new subscriber arrives", async () => {
    const { subscribeServerEvents } = await import("./useServerEvents");
    const off1 = subscribeServerEvents(() => {});
    FakeES.instances[0]!.emit({
      seq: 7,
      scope: "reset",
      screenId: null,
      taskId: null,
    });
    off1();

    // 断开发生在真断线（onerror），不是订阅归零：onerror 关掉旧连接并置 es=null；
    // 此刻无订户不挂自动重试 timer，等下一次订阅触发重建。
    FakeES.instances[0]!.onerror?.();
    expect(FakeES.instances[0]!.closed).toBe(true);

    // 新订户到来 → ensureConnected 发现 es 已断 → 重建连接并带 ?since=<lastSeq> 补发缺口。
    subscribeServerEvents(() => {});
    expect(FakeES.instances).toHaveLength(2);
    expect(FakeES.instances[1]!.url).toBe("/api/events?since=7");
  });

  it("does not broadcast a replayed sequence twice", async () => {
    const { subscribeServerEvents } = await import("./useServerEvents");
    const seen: number[] = [];
    subscribeServerEvents((ev) => seen.push(ev.seq));

    const event = {
      seq: 11,
      scope: "screens",
      screenId: "scr_1",
      taskId: null,
    };
    FakeES.instances[0]!.emit(event);
    FakeES.instances[0]!.emit(event);

    expect(seen).toEqual([11]);
  });

  it("broadcasts reset even when its sequence equals or precedes the current baseline", async () => {
    const { subscribeServerEvents } = await import("./useServerEvents");
    const seen: Array<[number, string]> = [];
    subscribeServerEvents((ev) => seen.push([ev.seq, ev.scope]));

    FakeES.instances[0]!.emit({ seq: 20, scope: "tasks", screenId: "scr_1", taskId: null });
    FakeES.instances[0]!.emit({ seq: 20, scope: "reset", screenId: null, taskId: null });
    FakeES.instances[0]!.emit({ seq: 0, scope: "reset", screenId: null, taskId: null });

    expect(seen).toEqual([
      [20, "tasks"],
      [20, "reset"],
      [0, "reset"],
    ]);
  });
});
