import { StrictMode } from "react";
import { createRoot } from "react-dom/client";
import { applyUiCssVars } from "./config/settings";
import { getLocale } from "./i18n/store";
import { loadStylePresets } from "./graph/stylePresets";
import { loadCutoutPrompts } from "./image/cutoutPrompts";
import { clientLog } from "./api";
import { installStutterWatch } from "./perf/stutterWatch";
import App from "./App";

applyUiCssVars();
document.documentElement.lang = getLocale(); // 启动即同步 <html lang>（语言来源：store，见 src/i18n/store.ts）
installStutterWatch((message, data) => clientLog("ui.stutter", message, data)); // 卡顿看门狗：真实使用中的长帧归因落日志
void loadStylePresets(); // 生图风格词库：启动时装载（图层编辑器 AI 弹窗触发时早已完成）
void loadCutoutPrompts(); // 抠图预制词：启动时装载（「AI 移除拆图」弹窗触发时早已完成）

createRoot(document.getElementById("root")!).render(
  <StrictMode>
    <App />
  </StrictMode>
);
