import { describe, expect, it } from "vitest";
import { migrateLayoutStrings, migrateLegacySessions } from "./idb";

describe("migrateLayoutStrings v4→v5 版面迁移", () => {
  it("旧快照存的版面文本（字符串）解析成对象；其它字段原样", () => {
    const out = migrateLayoutStrings([
      { screenId: "scr_A", name: "A", layoutJson: '{"items":[{"id":"a"}]}', versionKey: "v1" },
    ]);
    expect(out.failed).toEqual([]);
    expect(out.rows).toEqual([{ screenId: "scr_A", name: "A", layoutJson: { items: [{ id: "a" }] }, versionKey: "v1" }]);
  });

  it("已是对象 / null 的记录不动", () => {
    const rows = [{ screenId: "scr_B", layoutJson: { items: [] } }, { screenId: "scr_C", layoutJson: null }];
    const out = migrateLayoutStrings(rows);
    expect(out.failed).toEqual([]);
    expect(out.rows[0]).toBe(rows[0]);
    expect(out.rows[1]).toBe(rows[1]);
  });

  it("解析不了（或解析成非对象）：保留原串并记入 failed，不丢数据", () => {
    const out = migrateLayoutStrings([
      { screenId: "scr_D", layoutJson: "{坏" },
      { screenId: "scr_E", layoutJson: '"just a string"' },
    ]);
    expect(out.failed).toEqual(["scr_D", "scr_E"]);
    expect(out.rows.map((r) => r.layoutJson)).toEqual(["{坏", '"just a string"']);
  });
});

/**
 * v3 → v4：旧的按界面分桶 sessions 迁入按 sessionId 的 agentSessions。
 * 会话被搬过界面时，旧桶里可能同时有它的多份副本；迁移后每个会话号只能留一条，归最后一次快照里它所在的界面。
 */
const session = (sessionId: string) => ({ sessionId, title: sessionId, status: "closed", createdAt: 1, updatedAt: 2, messages: [], llm: [] });

describe("migrateLegacySessions 旧分桶会话迁移", () => {
  it("会话被搬过界面：A 桶的旧副本与 B 桶的新副本并存 → 只留一条，归快照时间更新的 B", () => {
    const out = migrateLegacySessions([
      { screenId: "scr_A", sessions: [session("sess_1")], updatedAt: 100 },
      { screenId: "scr_B", sessions: [session("sess_1"), session("sess_2")], updatedAt: 200 },
    ]);
    expect(out.map((s) => [s.sessionId, s.screenId]).sort()).toEqual([
      ["sess_1", "scr_B"],
      ["sess_2", "scr_B"],
    ]);
  });

  it("快照时间反过来：较新的快照仍在 A，则归 A（以最后一次快照为准）", () => {
    const out = migrateLegacySessions([
      { screenId: "scr_B", sessions: [session("sess_1")], updatedAt: 100 },
      { screenId: "scr_A", sessions: [session("sess_1")], updatedAt: 300 },
    ]);
    expect(out).toEqual([{ ...session("sess_1"), screenId: "scr_A" }]);
  });

  it("没有旧数据：迁移结果为空", () => {
    expect(migrateLegacySessions([])).toEqual([]);
  });
});
