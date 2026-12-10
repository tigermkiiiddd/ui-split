import path from "node:path";
import { fileURLToPath } from "node:url";
import { defineConfig } from "vitest/config";
import react from "@vitejs/plugin-react";

const __dirname = path.dirname(fileURLToPath(import.meta.url));
// ui-split 子项目自己的仓库根（settings.json / shared 都在 ui-split/ 下）
const repoRoot = path.resolve(__dirname, "..");

export default defineConfig({
  plugins: [react()],
  test: {
    environment: "node",
    include: ["src/**/*.test.ts"],
    setupFiles: ["src/i18n/testSetup.ts"],
  },
  base: "/",
  resolve: {
    alias: {
      "@repo-root": repoRoot,
    },
  },
  server: {
    port: 5174,
    fs: {
      allow: [repoRoot],
    },
    proxy: {
      "/api": {
        // 默认本机 7860；7860 被占（如本地镜像容器）时用 UISPLIT_API 指向另一个后端端口。
        target: process.env.UISPLIT_API ?? "http://127.0.0.1:7860",
        changeOrigin: true,
      },
    },
  },
  build: {
    outDir: "../www",
    emptyOutDir: true,
    // 本地单用户工具（127.0.0.1 自用）：不做压缩与旧目标转译。为什么关：
    // esbuild 对 >1MB 的 renderChunk 输入会落临时文件、Go 服务读后删除——本机环境
    // （2026-12-10 起，与 G: 盘 HttpListener 中毒同族）对该「新建即删」模式一律
    // Access is denied（连 >1MB transform 的最小复现都必炸）；关掉 minify 后
    // renderChunk 不再调 esbuild，构建恢复可用，产物体积对本地自用无意义。
    minify: false,
    target: "esnext",
    rollupOptions: {
      output: {
        // 第三方依赖进稳定的 vendor chunk，业务代码改动不会让它重命名；ag-psd 保持自己的懒加载 chunk
        manualChunks(id) {
          if (!id.includes("node_modules")) return undefined;
          if (id.includes("ag-psd")) return undefined;
          return "vendor";
        },
      },
    },
  },
});
