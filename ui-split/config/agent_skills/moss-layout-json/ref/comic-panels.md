# 多格漫画页（multi_panel）分镜纪律

适用：`summary.canvas = "multi_panel"` 的漫画页 / 分格叙事图。核心思路：**整页是版面设计，每一格是一个 object item，格内元素要么并进格 caption、要么用自己的框叠在格框内**。分镜的知识（格子怎么切、视线怎么走、气泡归谁）决定这些框怎么摆。

## 〇、从页面计划开始

这份文档只管把计划落成框。这页讲什么、分几格、谁说什么由 `comic-planning` 产出的页面计划决定；没有计划先退回要计划，别自己编剧情。

落框顺序：

1. **按计划定骨架**：先摆分格框，再摆人物框，最后摆字块
2. **整图 summary 写什么**：场景与基调
3. **每格画面描述写什么**：一格一件事（见「三段分工」，词怎么写见 `prompt-craft.md`）
4. **画出来不对**：先想「能不能加个框钉住」，再想改词（见「先加格子，再改词」，症状对照见 `prompt-craft.md`）

## 零、页面内容要撑满版面（实测决定成败）

画风带 comic / multi_panel 时，模型默认想画一整页漫画：**框没钉住的空地，它会自己补分格、补人、补乱字**，「NO lettering」句也拦不住。同一页同种子对照（2026-10-31）：

| 页面 | 结果 |
| --- | --- |
| 满版格 + 整图写「3 个女孩」+ 只有 1 个人物框 | 3/3 崩成多格乱字 |
| 同上，补齐 3 个人物框，外观仍是中文短句 | 乱字大减，但仍常被竖线切开、偶有幻觉气泡 |
| 3 个人物框，外观 + 姿势写全（英文 tag 式） | 3/3 单幅不切分，三人各在自己的位置 |

所以：

- **整图 summary 提到几个人，就要有几个人物框**，一个不能少。
- 人物框的 caption 写清这个人是谁：多高多大、身材、服装、脸；别只写一个称呼。**露多少由框决定，不写取景说明**（`waist-up` / `only head and torso` / `fully visible` 这类一律不写，要收紧就改框；口径见 `prompt-craft.md`「拒绝防御性提示词」）。
- 满版格别留空 caption：写清地点、光线和镜头。
- 这页要台词就写全字块，文字越齐全，模型越不会自己编字。

**满版大图 + 内嵌小格**（主场景铺满整页，下方压两三张小格）：大图用形状「满版」；小格的框完全落在大图内，形状用矩形并设边框，caption 开头写 `a small inset stuck onto the BOTTOM LEFT corner of PANEL ONE`。编译器按「大图 PANEL ONE、内嵌格随后」编号。人物框按所在格各放一个，同一人在两格出现就放两个框，分别写 `inside PANEL ONE only` / `inside PANEL TWO only`。

## 一、格子怎么切（版面骨架）

- **先定格数再定框**。常见骨架：2 格（上下对切，前因/后果）、3 格（竖排三连，起承转合的「起承转」）、4 格（2×2 或竖排四格，喜剧节拍）、1 大 + 2~3 小（主格压场，小格补细节）。
- **格与格之间留沟（gutter）**：格框之间留 24~48px 的纸面空隙，别把框贴死——贴死的格会糊成一张图（画布 ⚠ 会自动提醒）。全画布背景 item 承担纸面底色。
- **主格要大**：一页只有一个视觉重心。主格占页面 40% 以上，其余小格服从它。
- **不要铺满等大的方块格子**——最典型的平庸版式。大小差要拉开，中间穿插一两条横带或斜切。
- **格框全部走草稿坐标**，整数、16 画布内、互不越界。
- **元素框归属规矩（分两种情况，别混用）**：
  - **默认：元素框完全落在所属格框内。** 适用于绝大多数人物框、物件框、字块——越出格框=这张格没围住它，模型会把它画到别处。
  - **例外：故意出框。** 只有你要「人物冲出自己的格、压进相邻格」这一种效果时，才让这个人物框越过格线（做法见「五、破框」）。出框是有意为之的少数，不是框画歪的借口；越界后若不是这个意图，按默认情况把框收回格内。
- **尺寸纪律**：字越多、字号越小，越要往上加分辨率（低分辨率下文字层会被 VAE 解码糊掉）。四边留 8~16px 安全边，只有出血格向外越界。

## 二、编号与方位（编译器自动生成）

- 分格的 **`PANEL 编号 + 几何方位` 句由编译器自动生成**（铺在页面上的格按阅读顺序编号：行带自上而下、带内从右往左，内嵌格排在其后；方位从框位置推导，如 `PANEL ONE, the tall panel at the TOP on the RIGHT of the page`，满版格为 `the full-page panel filling the entire page`）——**格子的画面描述里不用再手写编号方位**，写画面内容即可。
- 生成规则天然与 bbox 一致（参考实现的手写方位与框不一致是其头号事故源）。
- **例外**：需要表达「与邻格的关系」这类版面语义（如分格自身越过格线）时，在画面描述里自己追加（如开头写 `PANEL ONE, broken out to the panel above`）——**已写 PANEL 开头的格，编译不覆盖**。
- **人物框跨格的出框句由编译器自动生成**（见「五、破框」），不用手写。
- 多视角不要写 left / right：同一格放两个视角，靠**两个角色框各自的位置**（一个框左半边、一个框右半边），文字写方位容易和页面方位打架。

## 三、三段分工

分格、人物框、字块各写什么，单源在 `prompt-craft.md`「三段分工」。无角色表时，同一人跨格要在每个人物框里重述外观。角色框收紧到 150~300px 宽。

## 四、视线怎么走（阅读顺序）

- 编译器按从右到左、从上到下编号；计划写明西式阅读时，方位句由作者在 caption 开头自写。
- 时间跳跃/闪回用**斜切格或异形格的近似矩形**表达，caption 里写明「倾斜的分格线」「出血到页面边缘」这类版面特征，框仍是矩形近似。

## 五、破框 / 出血 / 版式进阶

- **出血格**（形状下拉 bleed 系列）：可以超出画布、人物顶满纸边，是「一页一张大图」的主要手段；编译自动跳过边框短语。满版页用「满版」。
- **破框不是让人物冲到空白纸上**——那块白纸没内容，冲上去等于白扔版面。破框 = **人物块 bbox 越过自己格的格线 100~220px，压进相邻那格**。前提：相邻格是**同一个场景**。
- **句子由编译器自动补**：非格、非文字的框，重叠面积最大的格是它的所在格；另有格被压进的面积 ≥ 框自身面积 10%，就在 caption 前面补 `inside PANEL TWO and broken out to the PANEL ONE`（编号与方位句同源）。你只管把框摆过格线，不用写这句。
- **不会自动判为出框**：整块落在一格内；框边只擦过格线（压进邻格不足 10%）；整个吞下某个格的底纸/背景框；内嵌格压在宿主格上（人物在宿主格里碰到内嵌格不算跨格）；文字块。
- **你自己写了 `broken out`，编译不再追加**（尊重作者定义）。想写成别的措辞或指定别的邻格时用这条。
- **留白放标题**：页面顶部或斜角留白处放一个字块写标题（如 `Ornate stylized manga title logo in bold typography`），比让模型自己找地方塞字稳。

## 六、多格页面的硬规则

违反这几条时最典型的失败是「多画一颗头」和「人物跨格」：

1. **局部特写用普通物块**：眼睛、嘴唇、手、衣褶、招牌这类放大格，用 `camera:"xclose"`，caption 只写这块本身是什么。**任何带「人」描述的格都会被当成要画一个完整的人**，特写格里就会长出多余的头。
2. **两个人就两个角色框**：同格双人拆成两个框，两个框的 X 之间留 30~140px 空档，各自写 `standing far apart on opposite ends of the panel`；写进同一个框会画成肩贴肩。
3. **并排小格对齐顶边**（画布 ⚠ 自动提醒）：左右并列的两格 y1 取同一个值，否则其中一格的人会半截身子跨进旁边那格。
4. **小格用半身景别，靠字段不靠文字**：一页 6~7 格时把分格/人物框的 `camera` 设成 `medium`（中景），**不要往 caption 里写 `waist-up` / `thigh-up` / `full body`**——景别归 `camera` 字段，caption 里的取景说明是防御性写法（见 `prompt-craft.md`）。真要半身就把框收成半身。
5. **人物占比要够**：主格人物顶满 70~90%，镜头贴在脸/上半身/局部。中远景全身只留给「交代地点」那一格。
6. **一格一景别，且不写框外的东西**：`camera` 只能有一个值，常驻画面里的东西必须在框内看得见。
   小格（半身）里写地面、脚、墙角线，会把镜头往下拽、人压成四头身——和「写 full body」是同一个错的两种形态。
   细则见 `prompt-craft.md`「先定构图，再写内容」。

## 七、先加格子，再改词

一页画不对，九成不是词不够，是**格子不够**：

- **人物一多就拆框**：画面里有两个以上的人、位置又固定，就每人一个角色框；分格描述只写背景和大意。
- **分格描述尽量短**，能上 tag 就上 tag。
- 画出来一直不对，先想「能不能加一个格子把它钉住」，而不是把提示词写得更长更绕——长句里的从属关系模型读不懂，只会抓几个词乱放。

## 八、骨架示例（2×2 四格页，草稿口径）

```json
{
  "width": 1024, "height": 1536,
  "bbox_coord_space": "abs", "bbox_format": "xyxy",
  "summary": {
    "caption": "A four-panel comic page on cream paper, 2x2 grid with 32px gutters, ink line art with flat colors",
    "meta": ["comic page", "manga style"], "canvas": "multi_panel"
  },
  "items": [
    { "label": "object", "caption": "Full-canvas cream paper background with faint print texture", "bbox": [0, 0, 1024, 1536] },
    { "label": "object", "caption": "Rainy street at dusk, a girl in a yellow raincoat stands under a broken umbrella", "shape": "rect", "frame": "border", "bbox": [528, 48, 976, 720] },
    { "label": "object", "caption": "Close-up of the same girl's face, yellow raincoat hood, surprised eyes", "shape": "rect", "frame": "border", "bbox": [48, 48, 496, 720] },
    { "label": "object", "caption": "The girl crouches to pick up a wet kitten, rain streaks", "shape": "rect", "frame": "border", "bbox": [528, 752, 976, 1488] },
    { "label": "object", "caption": "Inside a warm cafe, the girl dries the kitten with a towel, steam from a cup", "shape": "rect", "frame": "border", "bbox": [48, 752, 496, 1488] },
    { "label": "text", "caption": "Rounded white bubble with black outline, tail pointing to the girl", "text": "えっ！？", "bbox": [300, 120, 470, 240] },
    { "label": "text", "caption": "Rectangular narration box at the top of the panel", "text": "——そして、店へ。", "bbox": [70, 790, 470, 870] }
  ]
}
```

（分格的 `PANEL 编号+方位` 句、格数句、文字锁由编译器自动生成，示例里不重复写。尺寸/格子只为示范骨架；实际按画幅与内容重切。）
