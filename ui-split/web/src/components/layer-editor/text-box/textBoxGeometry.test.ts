import { describe, expect, it } from "vitest";
import {
  isAutoTextBox,
  resizeTextBoxFrame,
  sameFrame,
  textBoxFrame,
  textBoxFromFrame,
  textBoxHandlePoints,
} from "./textBoxGeometry";

const fit = { inkW: 120, inkH: 40 };

describe("textBoxFrame（文本框在画布上的矩形）", () => {
  it("固定框 = 框本身，不看墨迹", () => {
    expect(textBoxFrame({ x: 10, y: 20, w: 300, h: 80 }, fit)).toEqual({ x: 10, y: 20, w: 300, h: 80 });
    expect(textBoxFrame({ x: 10, y: 20, w: 300, h: 80 }, null)).toEqual({ x: 10, y: 20, w: 300, h: 80 });
  });

  it("自动框（w/h 全缺省）= 墨迹外接框，左上角即框的 x/y", () => {
    expect(textBoxFrame({ x: 50, y: 60, w: null, h: null }, fit)).toEqual({ x: 50, y: 60, w: 120, h: 40 });
  });

  it("半自动：缺省的那一维取墨迹，给定的那一维保留", () => {
    expect(textBoxFrame({ x: 5, y: 5, w: 200, h: null }, fit)).toEqual({ x: 5, y: 5, w: 200, h: 40 });
    expect(textBoxFrame({ x: 5, y: 5, w: null, h: 90 }, fit)).toEqual({ x: 5, y: 5, w: 120, h: 90 });
  });

  it("自动框又无 fit 报告：墨迹尺寸未知，返回 null（不画）", () => {
    expect(textBoxFrame({ x: 0, y: 0, w: null, h: null }, null)).toBeNull();
    expect(textBoxFrame({ x: 0, y: 0, w: 200, h: null }, undefined)).toBeNull();
  });

  it("box 缺省（旧文档）= 原点自动框，取墨迹尺寸", () => {
    expect(textBoxFrame(undefined, fit)).toEqual({ x: 0, y: 0, w: 120, h: 40 });
    expect(textBoxFrame(null, fit)).toEqual({ x: 0, y: 0, w: 120, h: 40 });
  });

  it("isAutoTextBox：宽或高任一缺省即为自动", () => {
    expect(isAutoTextBox({ x: 0, y: 0, w: null, h: null })).toBe(true);
    expect(isAutoTextBox({ x: 0, y: 0, w: 10, h: null })).toBe(true);
    expect(isAutoTextBox({ x: 0, y: 0, w: 10, h: 10 })).toBe(false);
    expect(isAutoTextBox(null)).toBe(true);
  });
});

describe("resizeTextBoxFrame（拖手柄改框，锚定对侧）", () => {
  const base = { x: 100, y: 100, w: 200, h: 100 };

  it("右下角 se：右/下边随鼠标走，左上角不动", () => {
    expect(resizeTextBoxFrame(base, "se", 30, 20, 8)).toEqual({ x: 100, y: 100, w: 230, h: 120 });
  });

  it("左上角 nw：左/上边随鼠标走，右下角不动", () => {
    expect(resizeTextBoxFrame(base, "nw", 20, 10, 8)).toEqual({ x: 120, y: 110, w: 180, h: 90 });
  });

  it("边中点只动一维：e 只改宽、n 只改高与 y", () => {
    expect(resizeTextBoxFrame(base, "e", 50, 99, 8)).toEqual({ x: 100, y: 100, w: 250, h: 100 });
    expect(resizeTextBoxFrame(base, "n", 99, -40, 8)).toEqual({ x: 100, y: 60, w: 200, h: 140 });
  });

  it("最小边长夹住：边缩到几乎为零时保底 minSize", () => {
    // e 手柄：右边 300 - 198 = 102 → 宽 2 → 夹到 8，左边不动
    const r = resizeTextBoxFrame(base, "e", -198, 0, 8);
    expect(r).toEqual({ x: 100, y: 100, w: 8, h: 100 });
  });

  it("拖过对边 = 翻转（同裁剪口径），镜像出一个新框而不是负宽", () => {
    // nw 手柄拖过右下角：x 从 600 翻到右边 300，y 同理
    const r = resizeTextBoxFrame(base, "nw", 500, 500, 8);
    expect(r).toEqual({ x: 300, y: 200, w: 300, h: 400 });
  });

  it("亚像素位移取整", () => {
    expect(resizeTextBoxFrame(base, "se", 10.4, 0.4, 8)).toEqual({ x: 100, y: 100, w: 210, h: 100 });
  });

  it("自动框被拖动时从墨迹框起步，结果是固定框（脱离自动）", () => {
    const ink = { x: 50, y: 60, w: 120, h: 40 };
    const r = resizeTextBoxFrame(ink, "se", 30, 0, 8);
    expect(textBoxFromFrame(r)).toEqual({ x: 50, y: 60, w: 150, h: 40 });
    expect(isAutoTextBox(textBoxFromFrame(r))).toBe(false);
  });
});

describe("textBoxFromFrame / sameFrame", () => {
  it("写回用整数框，w/h 皆有值", () => {
    expect(textBoxFromFrame({ x: 1.6, y: 2.4, w: 30.2, h: 40.7 })).toEqual({ x: 2, y: 2, w: 30, h: 41 });
  });

  it("sameFrame 按整数四元组比较", () => {
    expect(sameFrame({ x: 1, y: 2, w: 3, h: 4 }, { x: 1, y: 2, w: 3, h: 4 })).toBe(true);
    expect(sameFrame({ x: 1, y: 2, w: 3, h: 4 }, { x: 1, y: 2, w: 3, h: 5 })).toBe(false);
  });
});

describe("textBoxHandlePoints（八个手柄落点）", () => {
  it("四角与四边中点按框的几何给出", () => {
    const pts = textBoxHandlePoints({ x: 10, y: 20, w: 100, h: 60 });
    const at = (id: string) => pts.find((p) => p.id === id);
    expect(pts).toHaveLength(8);
    expect(at("nw")).toEqual({ id: "nw", x: 10, y: 20 });
    expect(at("n")).toEqual({ id: "n", x: 60, y: 20 });
    expect(at("ne")).toEqual({ id: "ne", x: 110, y: 20 });
    expect(at("e")).toEqual({ id: "e", x: 110, y: 50 });
    expect(at("se")).toEqual({ id: "se", x: 110, y: 80 });
    expect(at("s")).toEqual({ id: "s", x: 60, y: 80 });
    expect(at("sw")).toEqual({ id: "sw", x: 10, y: 80 });
    expect(at("w")).toEqual({ id: "w", x: 10, y: 50 });
  });
});
