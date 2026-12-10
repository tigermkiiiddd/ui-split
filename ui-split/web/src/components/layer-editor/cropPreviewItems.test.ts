import { describe, expect, it } from "vitest";
import { cropPreviewItems } from "./useRemoveSplitAction";

describe("cropPreviewItems（弹窗与拆层表单共用的外扩预览框）", () => {
  it("移除框蓝、抠图框黄，矩形原样透传", () => {
    const removeRect = { x: 1, y: 2, w: 3, h: 4 };
    const cutoutRect = { x: 5, y: 6, w: 7, h: 8 };
    const items = cropPreviewItems(removeRect, cutoutRect);
    expect(items.map((i) => [i.color, i.rect])).toEqual([
      ["#9ec9ff", removeRect],
      ["#ffc266", cutoutRect],
    ]);
  });
});
