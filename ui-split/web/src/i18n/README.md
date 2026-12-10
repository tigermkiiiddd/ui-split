# 编辑器文案国际化（i18n）规则

编辑器支持 **中文（zh-CN）** 与 **English（en）** 两种界面语言。中文文案是源真相，英文必须与之结构一致。
语言列表与检测逻辑单源在仓库根 `shared/i18n/locale.ts`（与平台共用），这里只管编辑器自己的文案表与访问方式。

## 目录与分工

```
src/i18n/
  zh-CN/<ns>.json      中文命名空间文件（源真相，纯 JSON）
  en/<ns>.json         英文命名空间文件（与中文同结构）
  zh-CN/index.ts       汇总入口（登记所有命名空间）         ← 不要改
  en/index.ts          英文汇总入口                         ← 不要改
  format.ts            fmt() 占位替换、plural() 复数         ← 不要改
  messages.ts          Messages 类型、messagesFor()、msg()   ← 不要改
  store.ts             当前语言（单例）、setLocale、subscribe ← 不要改
  useMessages.ts       React 钩子 useMessages()/useLocale()  ← 不要改
  LanguageSwitch.tsx   中文 | EN 切换控件                    ← 不要改
  messages.test.ts     中英键集合 + 占位一致性守卫           ← 不要改
  format.test.ts       fmt / plural 单元测试                 ← 不要改
  noHardcodedText.test.ts  硬编码中文棘轮                    ← 不要改
  hardcodedTextBaseline.json  棘轮基线                       ← 不要手改
```

**命名空间**（每个文件由一个人负责，只改自己的那一对文件）：

| 命名空间 | 文件 | 管什么 |
| --- | --- | --- |
| `common` | `zh-CN/common.json`、`en/common.json` | 全局通用控件（语言切换等）。**不归提取者，禁止改** |
| `app` | `app.json` | 应用外壳：顶栏、项目/画布切换 |
| `layerEditor` | `layerEditor.json` | 图层编辑器及其工具栏、属性面板 |
| `layerEditorPanels` | `layerEditorPanels.json` | 图层编辑器的侧面板（图层列表、UI 拆分面板等） |
| `panels` | `panels.json` | 侧栏与面板：文件树、Agent 面板、设置面板 |
| `imageNode` | `imageNode.json` | 图片节点（`components/image-node/` 下的卡面、生成面板、版本栈） |
| `core` | `core.json` | 核心画布：画布、节点基础交互、连线、通用对话框 |
| `media` | `media.json` | 音频、视频、动画等媒体节点与播放控件 |
| `scene` | `scene.json` | 3D 场景编辑器与场景节点 |
| `editors` | `editors.json` | 独立编辑工具：像素、精灵表、帧切器、抠图等 |
| `misc` | `misc.json` | 不属于以上任何命名空间的零散文本 |

**只改你负责的命名空间文件对**（`zh-CN/<ns>.json` 与 `en/<ns>.json`）。不要改 `index.ts`、`messages.ts`、`format.ts`、`common`、
基线 JSON，也不要碰其它命名空间。需要新命名空间时先请示，不要自行登记。

## 怎么写文案

### 1. 中文先写，英文必须同步

在 `zh-CN/<ns>.json` 里加键，然后在 `en/<ns>.json` 里加同名键。两个文件结构必须完全一致：
键集合不同、或有占位符不一致，都会被 `messages.test.ts` 拦下；顶层缺命名空间由 `en/index.ts` 的类型标注报编译错误。

```json
// zh-CN/imageNode.json
{
  "generate": "生成",
  "versionCount": "共 {n} 个版本"
}
```

```json
// en/imageNode.json
{
  "generate": "Generate",
  "versionCount": "{n} versions"
}
```

### 2. 键名

- 一律 **camelCase**，按组件或功能分组，用嵌套对象表达层级：`imageNode.toolbar.crop`、`imageNode.toolbar.undo`。
- 键名描述「是什么」，不描述「怎么显示」：用 `deleteConfirm` 而不是 `redRedButton`。
- 同一个词在整个命名空间里只用一个键，不要同义重复。
- 值只能是字符串（或嵌套对象），**不要放函数**。消息文件是纯数据，不能执行代码。

### 3. 动态文本：`{name}` 占位 + `fmt()`

需要插入变量时，文案里写 `{name}` 占位，代码里用 `fmt()` 替换。占位名与中英两侧的集合必须一致（由 `messages.test.ts` 检查）。

```ts
import { fmt } from "../i18n/format";   // 或 import { fmt } from "../i18n/messages";
import { useMessages } from "../i18n/useMessages";

const m = useMessages();
fmt(m.app.createdProject, { name, path });  // "已创建项目：{name}（{path}）"
```

- `fmt(template, params)` 替换每个 `{name}`；没有对应参数的占位保持原样，便于发现漏传。
- 占位名只用字母、数字、下划线，且以字母或下划线开头。文案里的其它花括号（如 JSON 示例）不会被当作占位。
- 参数值是字符串或数字，由调用方先格式化好（如时长、百分比）。

### 4. 复数与分支：拆成两个键，或用 `plural()`

单复数用 `{ "one": …, "other": … }` 对象，代码里用 `plural()` 选形式：

```json
// zh-CN：中文没有单复数，两种形式写一样即可
{ "deleted": { "one": "已删除 {n} 个", "other": "已删除 {n} 个" } }
// en
{ "deleted": { "one": "Deleted {n} item", "other": "Deleted {n} items" } }
```

```ts
import { plural } from "../i18n/format";
plural(count, m.<ns>.deleted); // count 由 {n} 占位插入
```

- `plural(n, forms, params?)`：`n === 1` 选 `one`，其余（含 0）选 `other`；随后按 `{ n, ...params }` 插值。
- 语义不同、只是句式分支的，直接拆成两个键（如 `layerHasMask` 与 `layerNoMask`），不要把分支逻辑塞进文案。

### 5. 不要往消息里放逻辑

消息文件里**没有函数**。原先的「函数式文案」已全部改为 `{name}` 占位与 `plural()`。
条件拼接（有/无后缀、有/无数量）放在调用处，各分支用独立的键。

### 6. 英文要写得自然

英文面向游戏开发者，写地道的英文界面用语：短、直接、动词开头（"Save", "Add node", "Undo"）。
不要逐字直译中文句式。按钮文字尽量简短，避免超出控件宽度。

## 在哪里取文案

### React 组件内：`useMessages()`

```tsx
import { useMessages } from "../i18n/useMessages";

export function ImageToolbar() {
  const m = useMessages();
  return <button type="button">{m.imageNode.toolbar.crop}</button>;
}
```

`useMessages()` 订阅语言切换，语言变了组件会自动重渲染。

### 组件外（`graph/*.ts`、`api.ts`、hook 的纯辅助函数等）：`msg()`

```ts
import { msg } from "../i18n/messages";

export function describeError(code: string): string {
  return msg().core.errors.unknown;
}
```

`msg()` 在**调用时**按当前语言求值。

### 不要存成模块顶层常量

模块顶层的常量在模块加载时就固定了，切换语言后它不会更新：

```ts
// 错误：语言切换后这里仍是加载时的语言
const LABEL = msg().common.ok;

// 正确：包成函数，用到时再求值
const label = () => msg().common.ok;
// 或者直接在使用处调用 msg()
```

同理，`const OPTIONS = [{ label: "保存" }]` 这种静态数组也要改成函数或在组件里生成。

## 豁免：什么时候可以留着中文

棘轮会扫描 `src/` 下所有非测试的 `.ts`/`.tsx` 中含中文的字面量、模板片段和 JSX 文本。
下面几类**不是界面文案**，可以不迁移，但必须在同一行或上一行加豁免注释，写明理由：

```ts
// i18n-exempt: 写入日志，仅供开发者查看
pipeLog("保存失败", data);
```

豁免的典型情况：

- **日志**：发给 `clientLog`、`console`、后端日志的文本。
- **发给 AI 模型的 prompt 文本**：模型输出依赖原文，不能随界面语言变。
- **与后端或模型输出匹配的正则、字符串**：如解析模型回复里的中文标记。
- **持久化的数据值**：写进画布、项目文件、存档的值（用户数据不随界面语言改变）。

豁免注释格式：`i18n-exempt: <理由>`，写在含中文的那一行，或紧挨其上的一行。
**不要为了省事乱加豁免**，界面上看得到的中文一律迁移。

## 棘轮：只许减少，不许增加

`noHardcodedText.test.ts` 按文件统计未豁免的中文字面量数，与 `hardcodedTextBaseline.json` 比较：

- 你清理了某个文件的中文，计数下降，测试通过。
- 你在某个文件里新增了未豁免的中文，计数超过基线，测试失败。

因此：**不要手改基线 JSON**。清理完成后，统一由负责人运行一次
`I18N_BASELINE_UPDATE=1 npx vitest run src/i18n/noHardcodedText.test.ts` 更新基线。

## 验证

改完后在 `addons/sprite_pipeline/web` 下运行：

```
npx tsc --noEmit
npm test
```

- `messages.test.ts`：中英键集合一致、没有空字符串、每个键的 `{name}` 占位集合中英一致（失败时逐条打印键名）。
- `format.test.ts`：`fmt` 与 `plural` 的行为。
- `noHardcodedText.test.ts`：检查有没有新增硬编码中文。

## 语言切换的运行时行为

- 语言存于 localStorage 键 `sp-lang`，与平台共用。首次访问按浏览器语言检测（`zh*` 为中文，其余为英文）。
- 切换由顶栏的 `中文 | EN` 控件完成，`setLocale` 会更新 `<html lang>` 并通知所有订阅者。
- 启动时 `main.tsx` 同步一次 `<html lang>`。
