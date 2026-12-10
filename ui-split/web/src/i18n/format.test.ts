import { describe, expect, it } from "vitest";
import { fmt, plural } from "./format";

describe("fmt", () => {
  it("替换每个 {name} 占位", () => {
    expect(fmt("已删除 {n} 个", { n: 3 })).toBe("已删除 3 个");
    expect(fmt("{name} 和 {name}", { name: "A" })).toBe("A 和 A");
  });

  it("多个不同占位都替换，数字与字符串都可用", () => {
    expect(fmt("{ok}/{total} 通过", { ok: 2, total: 5 })).toBe("2/5 通过");
    expect(fmt("已创建项目：{name}（{path}）", { name: "猫岛", path: "D:/x" })).toBe(
      "已创建项目：猫岛（D:/x）",
    );
  });

  it("没有对应参数的占位保持原样", () => {
    expect(fmt("{a} 与 {b}", { a: "甲" })).toBe("甲 与 {b}");
    expect(fmt("无占位文本", {})).toBe("无占位文本");
  });

  it("不把非标识符形式的花括号当占位", () => {
    expect(fmt('{"k":1} {} {1x}', { k: "v" })).toBe('{"k":1} {} {1x}');
  });

  it("参数里的 $ 不被当作正则替换语法", () => {
    expect(fmt("价格 {p}", { p: "$&$1" })).toBe("价格 $&$1");
  });
});

describe("plural", () => {
  const forms = { one: "{n} item", other: "{n} items" };

  it("n === 1 用 one，其余（含 0 与负数）用 other", () => {
    expect(plural(1, forms)).toBe("1 item");
    expect(plural(0, forms)).toBe("0 items");
    expect(plural(2, forms)).toBe("2 items");
    expect(plural(-1, forms)).toBe("-1 items");
  });

  it("额外参数与 n 一起插值", () => {
    const f = { one: "{n} 层{mask}", other: "{n} 层{mask}" };
    expect(plural(1, f, { mask: "（含蒙版）" })).toBe("1 层（含蒙版）");
    expect(plural(3, f, { mask: "" })).toBe("3 层");
  });
});
