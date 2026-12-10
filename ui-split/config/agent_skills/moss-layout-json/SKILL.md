---
name: moss-layout-json
description: >-
  为 MOSS-Image（OpenMOSS 文生图，原生支持结构化版面控制）写或增量调整结构化版面（MossLayoutDoc），
  经 ui_split_layout 写到画布上（框立刻可见；出图由 ui_split_generate 按版面提交）。
  触发：从零设计一屏 UI、做一屏界面、排版面 / 出布局、按版面出图、改版面或调框、写 MOSS 版面的 items 与 rect。
  覆盖 summary/items 全字段、rect:{x,y,w,h} + 稳定 id、增量 ops.move 语义移动、多格漫画分镜页（canvas:multi_panel）、
  气泡归属与图内文字。当任务涉及「版面/构图要精确到框」——海报带字、漫画页、
  分格叙事图、HUD 界面图、多元素精确摆位——且目标出图模型是 MOSS 时使用；
  普通单场景描述类出图用自然语言 prompt，不走本 skill。
  漫画页只负责把页面计划落成框和画面提示词；讲什么、分几格、谁说什么归 comic-planning。
---

# MOSS-Image Layout JSON（结构化界面版面）

MOSS-Image 吃三种提示词：自然语言、tag 串、**JSON layout**。layout 的价值是把「每一块是什么、在哪」逐个钉死——模型按框渲染位置，而不是靠语言猜构图。在 ui-split 里，版面的载体是**界面画布**：`ui_split_layout` 接收结构化版面 `MossLayoutDoc`（`summary` + 扁平 `items[]`，每条使用左上原点像素 `rect: { x, y, w, h }` 与稳定 `id`），或接收增量补丁 `ops`（含 `ops.move` 语义移动）；出图时由后端纯代码机械翻译成下游 MOSS 协议（`abs_centralized` + `yxyx`），Agent 不必再手拼 `bbox_coord_space` / `bbox_format` / `[x1,y1,x2,y2]`。`ui_split_generate` 只读画布上现有的版面出图。

## 什么时候用 layout，什么时候不用

| 判定 | 用什么 |
|---|---|
| 画面有**多块要精确定位**的元素（分格、带字海报、UI 图、多个物体的明确摆位） | layout JSON（本 skill） |
| 单主体、氛围驱动、构图交给模型（人像、风景、情绪图） | 自然语言 prompt，不建 json 节点 |

拿不准时先问一句：这张图要不要「每块东西在哪个位置」由你说了算。要，layout；不要，自然语言。

## 三步

1. **写或改版面（`ui_split_layout`，`layout` 与 `ops` 二选一）**：
   - 会话还没有界面时先 `ui_split_new_screen`（已在某个界面上不要调它，建议用户点顶栏「+界面」开新界面重新聊）；画布尺寸用 `ui_split_canvas_size` 定好，版面顶层 `width`/`height` 与之一致。
   - **初稿整份写入（传 `layout`）**：把结构化 `MossLayoutDoc`（`width`/`height` + `summary` + 扁平 `items[]`，每条用 `rect: { x, y, w, h }`）交给 `ui_split_layout`。`id` 可省略，由后端自动分配稳定唯一 `m01`、`m02`…并在返回里给出每条的 `id` + `rect`。
   - **后续微调（传 `ops`，无需重写整份版面）**：要移动、缩放、对齐或增改删个别元素时，直接传 `ops`（支持 `add` / `update` / `move` / `remove` / `reorder` / `canvas` / `summary` / `style` / `vertical` / `characters`）。尤其是位置和尺寸微调，直接用 `ops.move` 按元素 `id` 语义移动（无需手算坐标），返回会列出每条变更前后的 `before` → `after` 坐标：
     ```json
     {
       "ops": {
         "move": [
           { "id": "m01", "up": 30 },
           { "id": "m02", "align": "center-x" },
           { "id": "m03", "align": "below", "relativeTo": "m02", "margin": 16, "dw": 40, "anchor": "center" }
         ]
       }
     }
     ```
2. **写 layout 细则**：按 `ref/layout-spec.md` 的字段表写；漫画页按页面计划落框，读 `ref/comic-panels.md`；每块的词怎么写读 `ref/prompt-craft.md`。分格、机位、气泡、画风用结构字段，别手写对应英文。写完看 `ui_split_layout` 返回的 `id` 与 `rect`（以及编译字数），有偏差直接用 `ops` 微调。
3. **出图**：版面写好、用户确认（或用户直接要出图）后调 `ui_split_generate`（只传 seed / count，模型不由你选）。它只读画布上现有的版面，**不收 prompt、不收元素清单**——画面描述全在 layout 的 summary / items 里，不另写一段 prompt 去补充或覆盖。界面上没有版面会被拒绝。返回 taskId 即向用户报告并停手。

## 写 layout 的硬规矩（违反=模型不认或乱画）

1. **只认 `summary` + 扁平 `items[]`**。`elements`/`children`/`parent`/`name`/`category`/`z` 是旧格式或拆层字段，不要混进版面。每条 item 允许携带稳定 `id`（可省，后端自动编 `m01`/`m02`…）与中文 `note` 等结构字段——它们只留在编辑器与落库版面里，送给 MOSS 模型前由后端纯代码机械翻译并自动剥离。
2. **画布宽高必须是 16 的正整数倍**，写在顶层 `width`/`height`；每条 `rect: { x, y, w, h }`（左上原点绝对像素）必须**完全在画布内**（`x>=0, y>=0, w>=1, h>=1, x+w<=width, y+h<=height`），越界整段被拒。
3. **统一写结构化 `rect: { x, y, w, h }`，由后端纯代码机械翻译给 MOSS**：
   - Agent 写给 `ui_split_layout` 的一律是结构化 `MossLayoutDoc`：`width`/`height` + `summary` + `items[{ id?, label, caption, rect: { x, y, w, h }, ... }]`（左上原点绝对像素，易读易改）。
   - **不必手拼** `bbox_coord_space` / `bbox_format` / `[x1,y1,x2,y2]`，也**不要**自己换算成中心原点 `yxyx`！提交出图时由后端唯一翻译器（`MossLayoutTranslator`）自动做坐标换算（`abs_centralized` + `yxyx`）、结构字段展开（`style`/`camera`/`bubble` 等）与白名单出口剥离（剥除 `width`/`height`/`id`/`rect`/`note` 等内部字段）。
4. **`rect` 是位置标注，不是边框**——它不画框、不贴边饰，只告诉模型「这块东西摆这里」。
5. **要逐字渲染的字必须进 `text` 字段**（换行手写 `\n`），写进 caption 只会被描述、不被渲染。
6. **背景用一个全画布 item 承载**（纸面/场景/底色），别只写在 summary.caption 里。
7. **前后遮挡写进 caption**：规范没有 z 字段，谁在前、挡住谁的哪一部分、接触阴影落在哪，三件事写进靠前那块的 caption 同一句里。数组顺序不是机制，别指望靠调顺序改遮挡。
8. **全局风格靠 `summary`（与 `style`）统一托底，不要把每个 `item` 都描写得特别复杂**：`summary.caption` 是整张图的连贯描述（构图、主体、场景、整体材质基调、光影氛围、统一配色与画风，60–120 词），不是标题、不是广告语；单个 `items[].caption` 保持简练（写清「是什么外形 + 核心区分色/特征 + 必要原文」即可），**禁止**在每个按钮、图标、面板里重复铺陈大段画风、渲染质感或繁琐装饰细节——否则每个元素互相抢戏、风格割裂，还会撑爆 MOSS 4000 字符上限。
9. **不写负面提示词**：所有 caption 一律正面描述「是什么」。要排除什么，就正面写它该是什么——想要成熟就写 `mature adult face`，不写「not childlike」；朝向写可见视角（`strict side profile facing right` / `seen from behind` / `we see the back of its head`），不写「不要看镜头」。否定句模型容易反着理解，或干脆把被否定的东西画出来。例外只有文字压制类官方句式：无文字声明（编译器自动加）与招牌/海报的 `blurred and unreadable, with NO text or lettering`。

第 10、11 条是同一件事的两面：**caption 不许参与取景决定**。10 管「别解释框裁到哪了」，11 管「别塞进框外的东西把镜头拽走」。

10. **不写防御性提示词与解释句——看见什么由 rect/bbox 决定，人数由唯一描述与框数决定**（2026-11-25 定稿；2026-11-30 增补）：caption 只描述「这块此刻长什么样」，不解释「观众会看见什么」，也不写给模型看的管理/数量话术（如 `The only character on screen`、`这是她唯一一次出现`、`do not draw extra characters`——解释句会被画出来或反向生效）。**同一人物的长相/服装/身份全文只写在它自己的 `character` 框**：UI 信息条/头像栏/徽章等附属控件一律写物体级外观，不重复写人物长相。**框已经决定了露多少**：框只框到腰，模型就只画到腰，再写 `half-len visible` / `only head and torso` / `feet fully outside the crop` 都是在跟框抢定义权，模型只好猜。也**不要写「完整」「全部」「完全」**（`fully visible` / `complete` / `entire`）——那是对结果的保证，不是对内容的描述。判据：这句话是在描述外观，还是在替框解释取景 / 给模型下数量指令？后者一律删。细则与正反例见 `ref/prompt-craft.md`「拒绝防御性提示词与解释句」。

11. **先定构图（景别），再写内容；绝不给画面外的机位需求**（2026-11-25 定稿）：**顺序不能倒——先把景别和取景范围钉死，再写这一块里有什么。**
    - **景别只写在 `camera` 结构字段**（`xclose`/`close`/`medium`/`wide`/`eye`/`low`/`high`/`ots`），不在 caption 里手写 `waist-up` / `full-length` / `medium shot`；**一个框只有一个景别，且必须与框的尺寸相符**（框到腰就不能写 `full-length shot`）。
    - **画面里看不见的东西一个字都不写**。大半身特写里写地面、水洼、墙角线、脚后跟，等于命令模型把镜头往下拽/往后退——人物被压小、构图散掉。贴墙站好用接触关系表达（`shoulder pressed flat against the wall`）就够，不需要地面来佐证。判据：**这句描述的东西，框里看得见吗？看不见就删。**
    - 背景 caption 同理：写背景里「有什么」，不写「从哪里看」（`buildings with barred windows` 可以，`puddles underfoot` 不行）。
    - 自查三句：①景别是什么、与框相符吗？②每样东西框里都看得见吗？③有没有哪句话在要求镜头移动/后退/低头？细则见 `ref/prompt-craft.md`「先定构图，再写内容」。

## 写完自查（交付前过一遍）

- [ ] 根对象是 `width`/`height` + `summary` + `items[]`，没有 `elements`/`children` 等旧字段，也不手写 `bbox_coord_space`/`bbox_format`
- [ ] `width`/`height` 存在且都是 16 的倍数
- [ ] 每个 item 都有 `label`/`caption`/`rect: { x, y, w, h }`；`label:"text"` 的 item 都有 `text`；显式 `id` 不重复（省略则由后端自动分配 `m01`/`m02`…）
- [ ] 每个 `rect` 宽高 ≥1 且完全在 `0,0..W,H` 内（微调优先用 `ui_split_layout` 的 `ops.move` 语义移动）
- [ ] 文案里没有 `\n` 以外的转义残留（`\"` 成对、无尾逗号）——JSON 本身要先能 parse
- [ ] 有遮挡的块，caption 里写了谁挡谁、挡住哪部分
- [ ] 所有 caption 都是正面描述，没有负面提示词（文字压制官方句式除外），也没有解释句 / 数量管理话术（如 `The only character on screen`）
- [ ] 同一人物的外观/长相/身份全文只出现在它自己的 `character` 框（UI 信息条头像、徽章、分格、背景框等不重复写人物描述）；`character` 框数量与 `summary` 人数一致
- [ ] 没有防御性取景说明：不写「露到哪 / 只看得到哪些部分 / 完全露出」，也不写框外看不到的部位——要收紧取景就改 `rect` / `ops.move`
- [ ] 每个框**只有一个景别**，写在 `camera` 字段而不是 caption；景别与框的尺寸相符（框到腰不写 full-length）
- [ ] caption 里每样东西框里都看得见；没有地面/墙角线/脚这类**把镜头往下拽**的框外内容
- [ ] 漫画页：summary 提到几个人就有几个人物框，人物框写全这个人是谁（外观/身材/服装/脸），分格 caption 不空
- [ ] 每块写了中文 `note`，画布上框的位置、层级、文字与意图一致
- [ ] 全局画风/材质/配色/光影集中在 `summary`（与 `style`）统一托底，单个 `items[].caption` 保持简练，没有在每个按钮/图标/面板里重复铺陈大段画风与繁琐细节
- [ ] 编译后整份版面尽量控制在 4000 字符以内（MOSS 厂商上限；超限不会拒收，`ui_split_layout` 写完会返回编译后字数与超限提醒，过长时建议精简冗余描述）

落框纪律见 `ref/comic-panels.md`；画面词的写法与症状排查见 `ref/prompt-craft.md`；全字段速查与 `ops` 增量操作见 `ref/layout-spec.md`；成人向页面的 tag 与模板见 `ref/adult-manga.md`（参与者必须是明确的成年人）。
