/**
 * 构建入口（npm run build 的实际载体）：先设置 ESBUILD_BINARY_PATH 再加载 vite。
 *
 * 为什么：Windows 上部分环境（杀软/驱动）会让 esbuild 的临时解包服务目录删除失败
 * （`remove ...\Temp\esbuild-xxx: Access is denied`，子进程退出与父进程 rm 的竞态，
 * 常驻化无效）。用 node_modules 里随包安装的 esbuild.exe 直接跑服务，
 * **完全绕开临时目录**；非 Windows 或二进制不存在时行为与默认完全一致。
 * env 必须在 vite/esbuild 被 import 之前设置（esbuild 在模块顶层读取一次）。
 */
import { existsSync } from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";

const here = path.dirname(fileURLToPath(import.meta.url));
const exe = path.resolve(here, "../node_modules/@esbuild/win32-x64/esbuild.exe");
if (process.platform === "win32" && !process.env.ESBUILD_BINARY_PATH && existsSync(exe)) {
  process.env.ESBUILD_BINARY_PATH = exe;
}

const { build } = await import("vite");
await build();
