// vitest 全局前置：测试默认用中文文案（源真相语言），断言里的中文字符串因此稳定。
// 个别测试若要验证英文，自己调用 setLocale("en") 并在用例结束后还原。
import { setLocale } from "./store";

setLocale("zh-CN");
