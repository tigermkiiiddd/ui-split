import { afterEach, describe, expect, it, vi } from "vitest";
import { ApiError, api, errorTextOf } from "./api";

/**
 * 错误信封口径：后端 4xx/5xx 一律 {"error":"…"}，message 只给那一句人话，
 * 原始体留在 rawBody 供需要读其它字段（如 rev）的调用方用。
 * 回归 2026-11-09 用户截图：整串 JSON（含 \uXXXX 转义码）被当提示渲染。
 */
describe("errorTextOf", () => {
  it("只取信封里的 error，不把整串 JSON 当提示", () => {
    const body = JSON.stringify({ error: "节点还没有 prompt：连线 text/json 上游" });
    expect(errorTextOf(body, "Bad Request")).toBe("节点还没有 prompt：连线 text/json 上游");
  });

  it("丢掉 error 之外的字段（rev/path 是给程序读的）", () => {
    const body = JSON.stringify({ error: "rev conflict: baseRev=1 current=2", rev: 2, canvas: { nodes: [] } });
    expect(errorTextOf(body, "Conflict")).toBe("rev conflict: baseRev=1 current=2");
  });

  it("非 JSON 体原样返回，不吞内容", () => {
    expect(errorTextOf("bad path", "Bad Request")).toBe("bad path");
  });

  it("空体回落到 statusText", () => {
    expect(errorTextOf("", "Internal Server Error")).toBe("Internal Server Error");
    expect(errorTextOf("   ", "Not Found")).toBe("Not Found");
  });

  it("JSON 里没有 error 字段时原样返回整串（不静默丢）", () => {
    expect(errorTextOf('{"detail":"x"}', "Bad Request")).toBe('{"detail":"x"}');
  });

  it("error 是空串时回落到整串", () => {
    expect(errorTextOf('{"error":"  ","rev":3}', "Bad Request")).toBe('{"error":"  ","rev":3}');
  });
});

describe("api() 错误双轨", () => {
  afterEach(() => vi.unstubAllGlobals());

  it("message 是人话，rawBody 保留服务端原始信封", async () => {
    const envelope = JSON.stringify({ error: "节点还没有 prompt：连线 text/json 上游", rev: 7 });
    vi.stubGlobal(
      "fetch",
      vi.fn(async () => new Response(envelope, { status: 400, headers: { "content-type": "application/json" } }))
    );

    const err = await api("/api/generate").catch((e: unknown) => e);

    expect(err).toBeInstanceOf(ApiError);
    const apiErr = err as ApiError;
    expect(apiErr.status).toBe(400);
    expect(apiErr.message).toBe("节点还没有 prompt：连线 text/json 上游");
    expect(apiErr.rawBody).toBe(envelope);
  });

  it("纯文本错误体：message 与 rawBody 都是原文", async () => {
    vi.stubGlobal("fetch", vi.fn(async () => new Response("bad path", { status: 400 })));

    const err = (await api("/api/x").catch((e: unknown) => e)) as ApiError;

    expect(err.message).toBe("bad path");
    expect(err.rawBody).toBe("bad path");
  });
});
