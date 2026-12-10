import { describe, expect, it } from "vitest";
import type { EditorTool } from "../useEditorLoop";
import {
  TOOL_GROUPS,
  groupOfMode,
  groupTooltip,
  modeForGroup,
  modeForKey,
  rememberMode,
  type LastModes,
  type ToolGroup,
  type ToolModeId,
} from "./toolGroups";

// 拆层工作台工具集：只保留覆盖「人工介入」的三组（移动 / 选区 / 文字），绘图类工具已全部删除。
const ALL_EDITOR_TOOLS: EditorTool[] = ["select", "ellipse", "move", "text"];

function group(id: string): ToolGroup {
  const g = TOOL_GROUPS.find((x) => x.id === id);
  if (!g) throw new Error(`找不到工具 ${id}`);
  return g;
}

describe("TOOL_GROUPS 结构", () => {
  it("共 3 组工具，顺序与规约一致", () => {
    expect(TOOL_GROUPS.map((g) => g.id)).toEqual(["move", "marquee", "text"]);
  });

  it("所有模式 id 全局不重复", () => {
    const ids = TOOL_GROUPS.flatMap((g) => g.modes.map((m) => m.id));
    expect(new Set(ids).size).toBe(ids.length);
  });

  it("一个快捷键字母只属于一个工具（同工具的模式可以共用）", () => {
    const owner = new Map<string, string>();
    for (const g of TOOL_GROUPS) {
      for (const m of g.modes) {
        if (!m.key) continue;
        expect(owner.get(m.key) ?? g.id, `字母 ${m.key} 被两个工具占用`).toBe(g.id);
        owner.set(m.key, g.id);
      }
    }
  });

  it("键位对齐 Photoshop：V M T；删掉的绘图/变换键不再绑定", () => {
    const keyOf = (id: string) => TOOL_GROUPS.flatMap((g) => g.modes).find((m) => m.id === id)?.key;
    expect([keyOf("move"), keyOf("select"), keyOf("ellipse"), keyOf("text")]).toEqual(["V", "M", "M", "T"]);
    // 绘图与变换类工具的键（B/E/I/G/U/L/W/N/P/R/S/K）一律不认
    for (const k of ["b", "e", "i", "g", "u", "l", "w", "n", "p", "r", "s", "k"]) {
      expect(modeForKey(k, from("move"))).toBeUndefined();
    }
  });

  it("工具表里的模式与画布工具一一对应：没有哪个模式是只挂名不能用的", () => {
    const modes = TOOL_GROUPS.flatMap((g) => g.modes.map((m) => m.id));
    expect([...modes].sort()).toEqual([...ALL_EDITOR_TOOLS].sort());
  });

  it("4 个 EditorTool 每一个都恰好属于某个工具的模式", () => {
    expect(ALL_EDITOR_TOOLS).toHaveLength(4);
    for (const t of ALL_EDITOR_TOOLS) {
      expect(groupOfMode(t), `工具 ${t} 没有归属`).toBeDefined();
    }
    const allModeIds = TOOL_GROUPS.flatMap((g) => g.modes.map((m) => m.id));
    for (const t of ALL_EDITOR_TOOLS) {
      expect(allModeIds.filter((id) => id === t)).toHaveLength(1);
    }
  });
});

function from(active: ToolModeId, last: LastModes = {}, cycle = false) {
  return { active, last, cycle };
}

describe("groupOfMode", () => {
  it("矩形 / 椭圆属于选区", () => {
    expect(groupOfMode("select")?.id).toBe("marquee");
    expect(groupOfMode("ellipse")?.id).toBe("marquee");
  });

  it("文字 / 移动各有归属", () => {
    expect(groupOfMode("text")?.id).toBe("text");
    expect(groupOfMode("move")?.id).toBe("move");
  });

  it("未知 id 返回 undefined", () => {
    expect(groupOfMode("nope" as EditorTool)).toBeUndefined();
  });
});

describe("modeForGroup", () => {
  it("没有记忆 → 第一个模式", () => {
    expect(modeForGroup(group("marquee"), {})).toBe("select");
  });

  it("有记忆 → 记忆的模式", () => {
    const last: LastModes = { marquee: "ellipse" };
    expect(modeForGroup(group("marquee"), last)).toBe("ellipse");
  });

  it("记忆的模式不属于该工具 → 第一个模式", () => {
    const last: LastModes = { marquee: "text" };
    expect(modeForGroup(group("marquee"), last)).toBe("select");
  });
});

describe("rememberMode", () => {
  it("返回新对象、不改入参", () => {
    const last: LastModes = { marquee: "select" };
    const next = rememberMode(last, "ellipse");
    expect(next).not.toBe(last);
    expect(last).toEqual({ marquee: "select" });
    expect(next.marquee).toBe("ellipse");
  });

  it("记住后 modeForGroup 返回它", () => {
    const next = rememberMode({}, "ellipse");
    expect(modeForGroup(group("marquee"), next)).toBe("ellipse");
  });

  it("未知模式原样返回同一个对象", () => {
    const last: LastModes = { marquee: "ellipse" };
    expect(rememberMode(last, "nope" as EditorTool)).toBe(last);
  });
});

describe("modeForKey", () => {
  it("M / m → select（矩形选区）；Shift+M 在矩形 / 椭圆间轮换", () => {
    expect(modeForKey("m", from("move"))).toBe("select");
    expect(modeForKey("M", from("move"))).toBe("select");
    expect(modeForKey("m", from("select", {}, true))).toBe("ellipse");
    expect(modeForKey("m", from("ellipse", {}, true))).toBe("select");
  });

  it("V → move，T → text（各自单模式）", () => {
    expect(modeForKey("v", from("select"))).toBe("move");
    expect(modeForKey("t", from("move"))).toBe("text");
  });

  it("当前已在该工具：再按字母原地不动，Shift+字母轮换并回环", () => {
    expect(modeForKey("m", from("select"))).toBe("select");
    expect(modeForKey("m", from("select", {}, true))).toBe("ellipse");
    expect(modeForKey("m", from("ellipse", {}, true))).toBe("select");
    expect(modeForKey("v", from("move", {}, true))).toBe("move");
  });

  it("记的模式不认这个键 → 认它的第一个模式", () => {
    expect(modeForKey("m", from("move", { marquee: "text" }))).toBe("select");
  });

  it("被删掉的键位一律不再绑定工具", () => {
    for (const k of ["b", "e", "i", "g", "u", "l", "w", "n", "p", "r", "s", "k"]) {
      expect(modeForKey(k, from("move"))).toBeUndefined();
    }
  });

  it("未绑定的键 → undefined", () => {
    expect(modeForKey("z", from("move"))).toBeUndefined();
  });
});

describe("groupTooltip", () => {
  it("选区工具：第一行「选区」，含矩形（M）、椭圆（M），用 \\n 分行", () => {
    const tip = groupTooltip(group("marquee"));
    const lines = tip.split("\n");
    expect(lines[0]).toBe("选区");
    expect(tip).toContain("矩形（M）");
    expect(tip).toContain("椭圆（M）");
    expect(lines.length).toBeGreaterThan(1);
  });

  it("移动工具是单行「移动（V）」", () => {
    expect(groupTooltip(group("move"))).toBe("移动（V）");
  });

  it("文字工具是单行「文字（T）」", () => {
    expect(groupTooltip(group("text"))).toBe("文字（T）");
  });

  it("不包含字面的 &#10;", () => {
    for (const g of TOOL_GROUPS) {
      expect(groupTooltip(g)).not.toContain("&#10;");
    }
  });
});
