import { act } from "react";

/**
 * 测试辅助：经顶栏下拉菜单取某条命令的菜单项（先点开菜单标题，必要时再展开子菜单）。
 *
 * 为什么是「取出来」而不是「一步点掉」：调用方有的要读 disabled / aria-checked，有的要在 `await act(async …)` 里点；
 * 菜单展开用同步 act 收敛，点击由调用方决定在哪个 act 里做。
 * 注意不要在 act 回调里调用本函数——外层 act 不退出，展开后的 DOM 不会刷新。
 */
export function openMenuItem(menuTitle: string, commandId: string, submenu?: string): HTMLButtonElement {
  const title = Array.from(document.body.querySelectorAll<HTMLButtonElement>(".le-menu-title")).find(
    (b) => b.textContent === menuTitle
  );
  if (!title) throw new Error(`找不到菜单「${menuTitle}」`); // i18n-exempt: 测试辅助（只被测试引用），报错文本仅测试可见，且按中文标题匹配 DOM 是测试逻辑
  if (title.getAttribute("aria-expanded") !== "true") {
    act(() => {
      title.click();
    });
  }
  if (submenu !== undefined) {
    const sub = Array.from(document.body.querySelectorAll<HTMLButtonElement>(".le-menu-sub-title")).find(
      (b) => b.querySelector(".le-menu-label")?.textContent === submenu
    );
    if (!sub) throw new Error(`菜单「${menuTitle}」里找不到子菜单「${submenu}」`); // i18n-exempt: 测试辅助（只被测试引用），报错文本仅测试可见
    if (sub.getAttribute("aria-expanded") !== "true") {
      act(() => {
        sub.click();
      });
    }
  }
  const item = Array.from(document.body.querySelectorAll<HTMLButtonElement>("[data-command-id]")).find(
    (b) => b.getAttribute("data-command-id") === commandId
  );
  if (!item) throw new Error(`菜单「${menuTitle}」里找不到命令 ${commandId}`); // i18n-exempt: 测试辅助（只被测试引用），报错文本仅测试可见
  return item;
}

/** 同步点掉一条菜单命令（命令本身是同步的场景）。 */
export function clickMenuItem(menuTitle: string, commandId: string, submenu?: string): void {
  const item = openMenuItem(menuTitle, commandId, submenu);
  act(() => {
    item.click();
  });
}

/** 收起已展开的菜单（只在确有菜单展开时按 Esc——否则这个 Esc 会落到编辑器的关闭级联上）。 */
export function closeMenus(): void {
  const anyOpen = Array.from(document.body.querySelectorAll(".le-menu-title")).some(
    (b) => b.getAttribute("aria-expanded") === "true"
  );
  if (!anyOpen) return;
  act(() => {
    window.dispatchEvent(new KeyboardEvent("keydown", { key: "Escape", code: "Escape", bubbles: true, cancelable: true }));
  });
}
