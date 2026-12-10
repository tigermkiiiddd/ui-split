# MOSS-Image 结构化版面（MossLayoutDoc）全字段与增量操作速查

口径：`ui_split_layout` 接收结构化 `MossLayoutDoc`（`width` / `height` + `summary` + 扁平 `items[]`，每条使用左上原点像素 `rect: { x, y, w, h }` 与稳定 `id`），或接收增量操作 `ops`（含 `ops.move` 语义移动）。
**后端纯代码机械翻译**：出图提交给 MOSS 模型时，后端 `MossLayoutTranslator` 自动把 `MossLayoutDoc` 翻译成官方协议（`bbox_coord_space:"abs_centralized"` + `bbox_format:"yxyx"` 中心原点，展开结构字段，并在白名单出口剥离 `width`/`height`/`id`/`rect`/`note` 等内部字段）——**Agent 不必手拼 `bbox_coord_space` / `bbox_format` / `[x1,y1,x2,y2]`**。

## 根字段（MossLayoutDoc）

| 字段 | 必填 | 含义 | 取值 |
|---|---|---|---|
| `width` | ✅ | 画布宽（像素） | 16 的正整数倍 |
| `height` | ✅ | 画布高（像素） | 16 的正整数倍 |
| `summary` | ✅ | 整张图摘要对象 | 见下表 |
| `items` | ✅ | 扁平元素数组（至少 1 条） | 见下表 |
| `style` | | 整页画风预设（翻译时置顶进 summary 并补 meta，出口剥离） | 见结构字段表 |
| `vertical` | | 气泡排版，缺省竖排（翻译后剥离） | `false` = 横排 |
| `characters` | | 角色表（翻译成 summary 末尾 `<\|character_list\|>`，出口剥离） | 字符串数组 |

## summary（整张图是什么）

| 字段 | 必填 | 含义 | 取值 |
|---|---|---|---|
| `caption` | ✅ | 整张图的连贯描述：构图、主体、场景、材质、光、风格 | 散文，建议 60–120 词 |
| `meta` | | 体裁标签，告诉模型「这是什么东西」 | 字符串数组，如 `["poster","studio photography"]` |
| `canvas` | | 画布结构 | `single` 单幅 / `multi_panel` 多格 / `collage` 拼贴 |
| `palette` | | 全局配色倾向 | 十六进制数组 |

## items[]（图里每一块）

| 字段 | 必填 | 含义 | 取值 |
|---|---|---|---|
| `id` | 可省 | 稳定元素 id（用于后续 `ops.move`/`update`/`remove` 定位；省略时后端自动分配 `m01`、`m02`…；出口自动剥离） | 非重复字符串，如 `"m01"`、`"btn_play"` |
| `label` | ✅ | 这块属于哪一类 | `object` 物体 / `character` 人物 / `text` 文字 |
| `caption` | ✅ | 这块**看起来**什么样：外形、核心区分色/特征、材质（保持简练，全局风格交由 `summary`/`style` 托底） | 散文 |
| `rect` | ✅ | 位置与大小（左上原点绝对像素，完整落在画布内） | `{ "x": 0, "y": 0, "w": 100, "h": 50 }`，`w>=1, h>=1` |
| `text` | text 类必填 | 要渲染的**逐字内容**；换行写 `\n` | 原文照抄 |
| `tags` | | 补充标签 | 字符串数组 |
| `palette` | | 这一块自己的配色 | 十六进制数组 |

禁止写入旧 scene / 拆层字段：`children` / `parent` / `elements` / `name` / `category` / `z`。

## 结构字段（落库保留，出图时由后端翻译展开并剥离）

这些字段直接写在 `MossLayoutDoc` 上，由后端翻译器按词库 `config/moss_layout_presets.json` 拼成短语，不用手写对应英文；写词库外的值不生效。

| 字段 | 位置 | 含义 | 取值 |
|---|---|---|---|
| `style` | 根 | 整页画风，置顶进 summary 并补 meta | `mono` `color` `sketch` `anime-cel` `shojo` `shonen` `western` `noir` `watercolor` `ink-wash` `ukiyo-e` `painterly` `pixel` `flat` `chibi` `retro-print` |
| `vertical` | 根 | 气泡排版，缺省竖排 | `false` = 横排 |
| `role` | item | 分格标记，算格数、自动编号 | `"panel"`（label 仍写 `object`） |
| `shape` | item | 分格形状 | `rect` `slant-top` `slant-side` `bleed-top` `bleed-bottom` `bleed-left` `bleed-right` `bleed-all` `circle` |
| `frame` | item | 分格边框，出血形状自动忽略 | `border` `none` `thick` |
| `camera` | item | 机位景别 | `eye` `high` `low` `wide` `medium` `close` `xclose` `ots` `dutch` |
| `bubble` | item | 字块的气泡类型 | `speech` `speech-notail` `shout` `whisper` `tremble` `thought` `heart` `narration` `narration-bare` `sfx` |
| `font` | item | 字块字体词 | 如 `serif` `handwritten` `calligraphy` |
| `note` | item | 中文备注，显示在框上，不进模型提示词 | 一句话说明这块是什么 |
| `size` | item | 可选字号/尺寸备注（不进模型提示词） | 整数 |
| `character` / `characterTag` | item | 关联角色标注（不进模型提示词） | 字符串 |

有分格时，格数句、阅读顺序句、文字锁或无文字声明由后端翻译器自动加进 summary，不用手写。无文字的页面会自动声明无文字，有文字时只画列出的文字。

## 坐标口径与后端机械翻译

- **Agent 与编辑器唯一口径**：顶层 `width`/`height` + 每条 `rect: { x, y, w, h }`，左上角为原点 `(0,0)`，`x` 向右增大、`y` 向下增大。
- **下游 MOSS 模型协议（后端自动翻译，Agent 不必手算）**：后端 `MossLayoutTranslator.ToModelJson` 在提交出图时自动把 `rect: { x, y, w, h }` 转为中心原点 `bbox: [y1, x1, y2, x2]`（`abs_centralized` + `yxyx`），并严格按 6 键白名单输出、剥离所有内部字段（`width`/`height`/`id`/`rect`/`note`/结构字段）。

## 全量写入骨架示例（`ui_split_layout` 传 `layout`）

```json
{
  "layout": {
    "width": 1024,
    "height": 1536,
    "summary": {
      "caption": "A warm cafe poster. A ceramic cup of latte sits on a walnut table ...",
      "meta": ["poster"],
      "canvas": "single",
      "palette": ["#3E2723", "#F5E9DA", "#C8A165"]
    },
    "items": [
      { "id": "bg", "label": "object", "caption": "Full-canvas warm paper background with subtle grain", "rect": { "x": 0, "y": 0, "w": 1024, "h": 1536 }, "note": "纸纹背景" },
      { "label": "object", "caption": "A bone-white ceramic latte cup ..., standing in front of the glass carafe; its left side occludes the carafe's lower-left body, small contact shadow under the base", "rect": { "x": 420, "y": 900, "w": 440, "h": 390 }, "note": "拿铁杯" },
      { "label": "text", "caption": "Large serif headline in deep brown, centered", "text": "MORNING\nROAST", "rect": { "x": 112, "y": 96, "w": 800, "h": 256 }, "note": "主标题" }
    ]
  }
}
```
> 上例中第 2、3 条省略了 `id`，后端会自动分配稳定 `m01`、`m02` 并在返回值 `items[]` 中给出。

## 增量修改与语义移动（`ui_split_layout` 传 `ops`，与 `layout` 互斥）

调框、改字、增删元素时**不必重写整份版面、不必手算坐标**，直接传 `ops`。固定应用顺序：`canvas` → `summary`/`style`/`vertical`/`characters` → `remove` → `add` → `update` → `move` → `reorder`。

| ops 字段 | 用途 |
|---|---|
| `add` | 新增条目数组（同 `items[]` 结构，`id` 可省自动编号） |
| `update` | 按 `id` 局部修改属性（`label`/`caption`/`rect`/`text`/`tags`/`palette`/`note` 等，未传字段保持原值） |
| `move` | 按 `id` 语义化移动/对齐/缩放数组，返回 `before` → `after` 坐标变更摘要 |
| `remove` | 按 `id` 删除元素（字符串数组） |
| `reorder` | 按 `id` 完整排列重排元素顺序 |
| `canvas` | `{ "width": 1280, "height": 720 }` 改画布尺寸（16 的倍数） |
| `summary` | 局部更新 `caption`/`meta`/`canvas`/`palette` |
| `style` / `vertical` / `characters` | 更新对应根字段 |

### `ops.move[]` 语义变换字段（执行顺序：① `align` → ② 尺寸 + `anchor` → ③ 平移 → ④ 边界校验/`clamp`）

| 字段 | 说明 |
|---|---|
| `id`（必填） | 目标元素 id（如 `"m01"`） |
| `up` / `down` / `left` / `right` | 方向平移像素（正整数；`up` 即 y 减、`down` 即 y 加） |
| `dx` / `dy` | 有符号位移像素（正=右/下，负=左/上） |
| `w` / `h` / `dw` / `dh` | 目标绝对宽高或增量宽高（缩放须结果 > 0） |
| `anchor` | 缩放锚点：`top-left`（缺省）\| `top` \| `top-right` \| `left` \| `center` \| `right` \| `bottom-left` \| `bottom` \| `bottom-right` |
| `align` | 对齐：`left` \| `right` \| `top` \| `bottom` \| `center-x` \| `center-y` \| `center` \| `above` \| `below` \| `left-of` \| `right-of`（后四项必填 `relativeTo`） |
| `relativeTo` | 参考元素 id（缺省相对画布） |
| `margin` | 对齐/相对定位间距像素（缺省 0） |
| `clamp` | `true` 时越界自动贴边钳制进画布；缺省 `false`（越界明确报错） |

**增量语义移动示例**：
```json
{
  "ops": {
    "move": [
      { "id": "m01", "up": 30 },
      { "id": "m02", "align": "center-x" },
      { "id": "m02", "align": "below", "relativeTo": "m01", "margin": 16, "dw": 40, "anchor": "center" }
    ]
  }
}
```

## 经验

- 文字块越碎越难渲染：同字数下拼成一块比拆成十几块稳。
- 换行必须手写 `\n`，自动换行不可靠。
- 画布尺寸定了就别随手改：`rect` 是绝对像素，改尺寸不会等比缩放，可用 `ops.move` 批量调整元素位置。
- 写完或改完看一眼 `ui_split_layout` 返回的 `items` / `changes` 与编译字数再交付。
