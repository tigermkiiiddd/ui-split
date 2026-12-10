// 英文文案的汇总入口。结构必须与 zh-CN/index.ts 一致：类型即 zhCN 的形状，
// 顶层缺命名空间、命名空间内缺键都会在这里报编译错误（多出的键由 messages.test.ts 的键集合比对拦住）。
import type { zhCN } from "../zh-CN";
import app from "./app.json";
import common from "./common.json";
import core from "./core.json";
import editors from "./editors.json";
import imageNode from "./imageNode.json";
import layerEditor from "./layerEditor.json";
import layerEditorPanels from "./layerEditorPanels.json";
import media from "./media.json";
import misc from "./misc.json";
import panels from "./panels.json";
import scene from "./scene.json";

export const en: typeof zhCN = {
  common,
  app,
  layerEditor,
  layerEditorPanels,
  panels,
  imageNode,
  core,
  media,
  scene,
  editors,
  misc,
};
