import { describe, expect, it } from "vitest";
import { en } from "./en";
import { zhCN } from "./zh-CN";

// 把对象展开成叶子路径：文案全部是字符串叶子（动态文本用 {name} 占位，见 format.ts）。
function leafEntries(obj: Record<string, unknown>, prefix = ""): Array<[string, unknown]> {
  const out: Array<[string, unknown]> = [];
  for (const key of Object.keys(obj).sort()) {
    const value = obj[key];
    const path = prefix ? `${prefix}.${key}` : key;
    if (value !== null && typeof value === "object") {
      out.push(...leafEntries(value as Record<string, unknown>, path));
    } else {
      out.push([path, value]);
    }
  }
  return out;
}

const PLACEHOLDER = /\{([A-Za-z_][A-Za-z0-9_]*)\}/g;

// 一段文案里出现的 {name} 占位名集合（排序去重，便于比对）。
function placeholdersOf(text: string): string[] {
  const names = new Set<string>();
  for (const match of text.matchAll(PLACEHOLDER)) names.add(match[1]);
  return [...names].sort();
}

describe("文案表结构", () => {
  it("zh-CN 与 en 的键集合完全一致", () => {
    const zhKeys = leafEntries(zhCN).map(([k]) => k);
    const enKeys = leafEntries(en).map(([k]) => k);
    expect(enKeys).toEqual(zhKeys);
  });

  it("没有空字符串文案", () => {
    for (const [locale, table] of [
      ["zh-CN", zhCN],
      ["en", en],
    ] as const) {
      for (const [path, value] of leafEntries(table)) {
        if (typeof value === "string") {
          expect(value.trim(), `${locale} ${path}`).not.toBe("");
        }
      }
    }
  });

  it("每个键的 {name} 占位集合在 zh-CN 与 en 之间一致", () => {
    const enLeaves = new Map(leafEntries(en) as Array<[string, string]>);
    const mismatches: string[] = [];
    for (const [path, zhValue] of leafEntries(zhCN) as Array<[string, string]>) {
      const enValue = enLeaves.get(path);
      if (enValue === undefined) continue; // 缺键由上一条用例报告
      const zhSet = placeholdersOf(zhValue).join(",");
      const enSet = placeholdersOf(enValue).join(",");
      if (zhSet !== enSet) {
        mismatches.push(`${path}  zh={${zhSet}}  en={${enSet}}`);
      }
    }
    // 失败时逐条打印出问题的键，便于按命名空间分派修复。
    expect(
      mismatches,
      `占位不一致的键（${mismatches.length} 个）：\n${mismatches.join("\n")}`,
    ).toEqual([]);
  });
});
