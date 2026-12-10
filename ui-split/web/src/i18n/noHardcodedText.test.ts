// 硬编码中文棘轮：src 下非测试源码里含 CJK 的字面量 / 模板片段 / JSX 文本，按文件计数，
// 不得超过 hardcodedTextBaseline.json 的记录。数量只许下降；新增中文请改用 useMessages() / msg()，
// 或在同行或上一行写 `i18n-exempt: <理由>` 豁免（日志、发给模型的 prompt、与后端/模型输出匹配的正则等）。
// 更新基线（仅在确实清理了文案后）：I18N_BASELINE_UPDATE=1 npx vitest run src/i18n/noHardcodedText.test.ts
import { readdirSync, readFileSync, statSync, writeFileSync } from "node:fs";
import { dirname, join, relative, resolve, sep } from "node:path";
import { fileURLToPath } from "node:url";
import * as ts from "typescript";
import { describe, expect, it } from "vitest";

const HERE = dirname(fileURLToPath(import.meta.url)); // src/i18n
const SRC_DIR = resolve(HERE, "..");
const ZH_DIR = resolve(HERE, "zh-CN");
const BASELINE_PATH = join(HERE, "hardcodedTextBaseline.json");
const CJK = /[一-鿿]/;
const EXEMPT_MARK = "i18n-exempt";

function listSourceFiles(dir: string): string[] {
  const out: string[] = [];
  for (const name of readdirSync(dir)) {
    const full = join(dir, name);
    if (statSync(full).isDirectory()) {
      if (full === ZH_DIR) continue; // 中文文案本身就是源真相，不计入
      out.push(...listSourceFiles(full));
    } else if (
      (name.endsWith(".ts") || name.endsWith(".tsx")) &&
      !name.endsWith(".d.ts") &&
      !/\.test\.tsx?$/.test(name)
    ) {
      out.push(full);
    }
  }
  return out;
}

function isTextNode(node: ts.Node): node is ts.StringLiteral | ts.NoSubstitutionTemplateLiteral | ts.TemplateHead | ts.TemplateMiddle | ts.TemplateTail | ts.JsxText {
  return (
    ts.isStringLiteral(node) ||
    ts.isNoSubstitutionTemplateLiteral(node) ||
    ts.isTemplateHead(node) ||
    ts.isTemplateMiddle(node) ||
    ts.isTemplateTail(node) ||
    ts.isJsxText(node)
  );
}

function countFile(file: string): number {
  const text = readFileSync(file, "utf8");
  const kind = file.endsWith(".tsx") ? ts.ScriptKind.TSX : ts.ScriptKind.TS;
  const sf = ts.createSourceFile(file, text, ts.ScriptTarget.Latest, true, kind);
  const lines = text.split("\n");

  const isExempt = (node: ts.Node): boolean => {
    const line = sf.getLineAndCharacterOfPosition(node.getStart(sf)).line;
    if ((lines[line] ?? "").includes(EXEMPT_MARK)) return true;
    return line > 0 && (lines[line - 1] ?? "").includes(EXEMPT_MARK);
  };

  let count = 0;
  const visit = (node: ts.Node): void => {
    if (isTextNode(node) && CJK.test(node.text) && !isExempt(node)) count++;
    ts.forEachChild(node, visit);
  };
  visit(sf);
  return count;
}

function collectCounts(): Record<string, number> {
  const out: Record<string, number> = {};
  for (const file of listSourceFiles(SRC_DIR)) {
    const n = countFile(file);
    if (n > 0) out[relative(SRC_DIR, file).split(sep).join("/")] = n;
  }
  return out;
}

function sortedRecord(obj: Record<string, number>): Record<string, number> {
  return Object.fromEntries(Object.keys(obj).sort().map((k) => [k, obj[k]]));
}

describe("硬编码中文文案棘轮", () => {
  it("每个文件的未豁免中文字面量数不超过基线", () => {
    const counts = collectCounts();

    if (process.env.I18N_BASELINE_UPDATE === "1") {
      writeFileSync(BASELINE_PATH, JSON.stringify(sortedRecord(counts), null, 2) + "\n", "utf8");
      return;
    }

    const baseline = JSON.parse(readFileSync(BASELINE_PATH, "utf8")) as Record<string, number>;
    const regressions: string[] = [];
    for (const [file, n] of Object.entries(counts)) {
      const allowed = baseline[file] ?? 0;
      if (n > allowed) regressions.push(`${file}: ${n} > 基线 ${allowed}`);
    }
    expect(regressions, "新增硬编码中文：改用 useMessages()/msg()，或加 i18n-exempt 豁免").toEqual([]);
  });
});
