# MOSS 画面提示词技巧

把内容写成模型画得对的话。经验来自 MOSS 官方漫画技巧与 manga studio 的实画记录，标「实测」的是本仓库同种子对照验证过的。

## 语序：先光后物

文本编码器是单向的，写在后面的词影响不到前面的词。同一段 caption 按这个顺序写：

1. 镜头与光：`low-angle shot in a dim corridor, lit only by one cool green fluorescent tube`
2. 人物与环境：谁、穿什么、房间长什么样
3. 动态与表情：这一块在做什么
4. 收尾约束：交给编译器的官方声明（无文字声明、文字锁自动加）——手写内容不写否定句

先写 `white shirt`，末尾才补绿色灯光，只有灯管会变绿，衬衫和脸还是暖白。

## 三段分工

一页出问题，九成是写重了。

| 写在 | 写什么 | 不要写 |
|---|---|---|
| 分格 caption | 场景、道具、光、机位（能用 tag 就用 tag） | 人物长相、服装、表情（特写格除外） |
| 人物框 caption | 这个人是谁：多高多大、身材、服装、脸 + 一句位置关系 | 解释句（「这是她唯一一次出现」会被画出来）；「露到哪 / 看得见什么」类取景说明 |
| 字块 caption | 位置 + 说话人：`in the TOP LEFT of PANEL ONE, SPOKEN BY CHARACTER TWO` | 气泡形状（`bubble` 字段已经给了） |

- **同一个人只在人物框里写**：分格 caption、背景框或其它物体框再写一遍，模型会画两份。
- **UI / HUD 界面同口径**：中央立绘/角色展示区 = 人物框（`character`），玩家信息条、头像栏、徽章、技能卡、活动横幅等附属控件 = 物体框（`object`）。人物长相、发色、服装、身份词（如 `silver-haired anime girl`）全文只留在人物框那一处；头像栏/信息条只写物体级外观（如 `gold-rimmed circular portrait medallion`），绝不重复写该角色的长相或身份——写两处就会在空地多画一个全身人。
- **文字方位要和框一致**：说在左，框就得在左。
- **人物框收紧**：别占满整格，占太宽模型会往空处再塞一个人。

## 全局风格靠 summary（与 style）统一托底，单块保持简练（2026-11-30 定稿）

**核心技巧：全局风格靠 `summary`（与 `style`）统一托底，不要把每个 `item` 都描写得特别复杂！**

- **全局统一放 `summary`**：整张图的画风、整体材质基调、光影氛围、统一配色由 `summary.caption`（与 `style`）集中定调。
- **单个 `items[].caption` 保持简练**：写清「是什么外形 + 核心区分色/特征 + 必要原文」即可，**禁止**在每个按钮、图标、面板里重复铺陈大段画风、渲染质感或繁琐装饰细节。
- **过度描写的代价**：每个元素互相抢戏导致整屏风格割裂、局部杂乱失真，同时很快撑爆 MOSS 4000 字符上限。

## 拒绝防御性提示词与解释句（2026-11-25 定稿；2026-11-30 增补解释句）

**看见什么由 bbox 决定，有几个人由「唯一人物描述 + character 框数 + summary 人数」决定，都不由 caption 解释。** 框摆在哪儿、多大、跟谁重叠，模型自己看得懂；caption 一写「能看到什么」或「屏幕上只有几个人」，就是在跟框抢定义权或塞管理话术，模型轻则反着画、重则把句子当文字或额外人物画进画面。

判据一句话：**这句话是在描述「这块此刻长什么样」，还是在替框解释取景 / 给模型下数量和管理指令？** 后者一律删。

| 写法 | 判定 | 为什么 |
|---|---|---|
| `The only character on screen: silver-haired girl...` / `这是她唯一一次出现` | ❌ 删 | 解释句 / 数量管理话术，会被模型当成画面内容、莫名文字或反向触发；控人数靠全文只写一处 + 人物框数对齐，不靠 caption 喊话 |
| `do not draw extra characters` / `no duplicate figures` | ❌ 删 | 否定句 + 管理话术，双重踩雷（见负面提示词条） |
| `half-len visible at the bottom of the frame` | ❌ 删 | 框只框到腰，模型自然只画到腰——写它等于怀疑框 |
| `only head and torso shown` / `waist-up` | ❌ 删 | 同上；要半身就把框改成半身，不要在文字里补 |
| `feet fully outside the crop` | ❌ 删 | 典型防御句：为了「补齐」而否认框外的东西 |
| `heavy black shoes planted on the ground behind her heels` | ❌ 删 | 「脚」这件事框里根本看不到，写它=硬塞画框外的东西进来 |
| `no gap, face fully visible` | ❌ 删 | 负向保证句，模型会反着理解（见下条负面提示词） |
| `facing the camera` | ✅ 留 | 描述姿态本身，是画面事实 |
| `pressed tight against her back` | ✅ 留 | 描述可见的位置关系，不是「你能看到什么」的保证 |

**人物框只写这个人是谁**：多高多大、身材、服装、脸。位置和露多少由框决定，不用文字交代。一句话位置关系（`pressed against her back`）可以留，因为它说的是两人之间的关系，不是解释取景。

配套推论：

- **框裁到哪就写到哪**。写到框外的部位（脚、鞋、地面），模型会把它强行塞进框里，或者把框撑开。
- **不要写「完整」「全部」「完全」**（`fully visible` / `complete` / `entire`）。它们是对结果的保证，不是对内容的描述。
- **别用文字补框没表达的事**。要「只露上半身」→ 把框改小，不要在 caption 里声明只露上半身。

## 先定构图，再写内容（2026-11-25 定稿）

**顺序不能倒：先定大方向（景别 + 取景范围），再写这一块里有什么。** 景别定了，画面里能出现什么就定了；反过来先写字、再让模型自己找机位，等于把构图交给运气。

### 一、景别先落定，且只能有一个

- **景别写在 `camera` 结构字段**（`xclose` 大特写 / `close` 特写 / `medium` 中景 / `wide` 全景 / `eye` 平视 / `low` 仰视 / `high` 俯视 / `ots` 过肩），不在 caption 里手写 `waist-up` / `full-length` / `medium shot`。
- **景别必须和框一致**。框只框到腰，就不能写 `full-length shot`——这是 2026-11-25 在 `alley_crowd_layout` 实测踩到的：
  节点 #9 的框是 `y 260~860`（画布 1024 高，约 60% 高度、明显是中景/半身），caption 却写
  `full-length shot` + 「腰际机位」，两句话互相拆台，模型只能猜。
- **一页/一个框只有一个景别**。不要在一段 caption 里写两个（`medium shot ... and also a full-length view`）。
  要两个景别就开两个框。

### 二、不写画框外的东西——镜头的锚点不能被拉走

**这是构图跑偏最大的单一来源。** 画面里没有的东西，写进 caption 就是在给模型下「镜头往下/往后退」的指令。

判据：**这句话描述的东西，在框里看得见吗？** 看不见 → 删。

| 写法 | 判定 | 为什么 |
|---|---|---|
| 大半身特写里写 `puddles and wet concrete underfoot` / 地面水洼 | ❌ 删 | 景别到腰，地面在框外；写它会把镜头往下拽，人物被压小 |
| 半身特写里写 `the corner line where the wall meets the pavement` / 墙角线 | ❌ 删 | 墙角线只在地面交线处可见，等于要求镜头退到全身 |
| 人贴着墙站着，写 `heels planted on the ground` / 脚后跟 | ❌ 删 | 脚在框外；「贴墙」已经表达了站姿和距离，不需要地面来佐证 |
| `his left shoulder pressed against her shin and ankle`（框内看不到脚踝） | ❌ 删或改框 | 跨界部位：要么把框拉到能看见，要么只写可见段（`against her thigh`） |
| `facing the camera, framed from mid-thigh up` | ❌ 删后半句 | `facing the camera` 留；`framed from...` 是取景说明，归框 |
| `warm ceiling light from above and slightly behind her` | ✅ 留 | 光在框内可见（打在脸上/肩上），是画面事实 |
| `the alley recedes behind her into dusk haze` | ✅ 留 | 纵深在框内看得见，且它约束的是背景而**不是**机位 |

### 三、背景也不能借机位

背景 caption 同样受这条约束。**写背景里"有什么"，不写"从哪里看"**：

- ✅ `two rows of grimy low-rise buildings with barred windows, tangled overhead wires`
  （这些在画面纵深里看得见）
- ❌ `puddles underfoot` / `the ground at his feet` / `the pavement stretching away`
  （要求镜头往下或后退才能成立）

贴墙、贴墙角的姿态，用**接触关系**表达就够了（`shoulder pressed flat against the wall`），
不需要再补地面、墙脚、地板缝——那是给镜头加需求的废话。

### 四、自查口诀

写完一个框，问三句：

1. **景别是什么？** 有且只有一个，且与框的尺寸相符。
2. **caption 里每样东西，框里都看得见吗？** 看不见的删掉。
3. **有没有哪句话在要求镜头移动/后退/低头？** 有就删——构图归 bbox，不归文字。

## 词要短、要实

- tag 比长句可靠，长句里的从属关系模型读不懂，只会抓几个词乱放。
- 提示词写长不等于画得准。画不对先想加一个框钉住，不是把词写得更绕。
- **负面提示词一律不写**（2026-11-16 定稿）：要排除什么就正面写它该是什么——想要成熟就写 `mature adult face`，不写「not childlike」；朝向写可见视角（`strict side profile facing right` / `seen from behind` / `we see the back of its head`），不写「不要看镜头」。否定句模型容易反着理解，或把被否定的东西画出来。例外：文字压制（招牌/海报的 `blurred and unreadable, with NO text or lettering`）与编译器自动加的无文字声明。
- 汉字名会被当成要画的字，提示词里的人名用罗马音。
- 人名也可能被画到道具上（实测：角色名出现在啤酒罐上）。道具容易带字时，写明它是空白的，比如 `plain silver can with no label`，并写进 caption 末尾。这条写法尚未实测。

## 气泡

| 项 | 值 |
|---|---|
| 气泡框 | 窄而高，竖排时宽 80–100、高 150–300，横着铺会压到画面主体 |
| 气泡位置 | 离其他人的头至少 80px，离自己的头 20–40px |
| 拟声词 | 当图形用，框直接压在动作部位上 |
| 竖排数字 | 写成汉字，阿拉伯数字在竖排里会叠成乱码 |
| 竖排人名 | 中间不留半角空格，空格会被画成圆圈 |

**尾巴指错人是最高频的失败**：

- 说话人不在画面里，用 `bubble: speech-notail`，否则模型把尾巴连到最近的头上。
- 内心气泡要求想事情的人就在这一格，否则小圆点会连到别人身上。

## 画面里的文字

- 手机屏幕、书页：字块 caption 写明 `HORIZONTAL lettering`。
- 海报、招牌、传单：描述成 `blurred and unreadable, with NO text or lettering`。只要允许它有字，模型就会糊一堆假字。

## 排查

画出来不对，按这张表倒着找。

| 症状 | 原因 | 怎么改 |
|---|---|---|
| 单幅页崩成多格，满页乱字（实测） | 人物框比整图描述的人数少，框没钉住的空地被模型自己补 | 补齐人物框，写清每个人是谁 |
| 补了框仍被竖线切开（实测） | 框内描述太短 | 写全这个人是谁（外观/身材/服装/脸），满版格写清地点和镜头 |
| 一格画成三个人 / UI 画面多出额外角色 | 同一人写在两处（分格+人物框，或 UI 立绘+信息条头像/徽章描述） | 人物长相全文只留人物框一处；头像栏/信息条等改写纯物体描述（如金色圆形饰牌），禁止往 caption 加 `The only character` 类解释句或否定句 |
| 人物半截跨进隔壁格 | 并排两格顶边不齐，或框超出自己的格 | 对齐顶边，收紧框 |
| 特写格长出多余的头 | 放大格用了 `character` | 换成物块 + `camera:"xclose"`，caption 只写这块是什么 |
| 气泡尾巴连到别人的头 | 气泡贴着别人的头，或说话人不在画面 | 拉开距离；换 `speech-notail` |
| 服装串到别的角色 | 否定描述反向生效，或角色描述串味 | 改正面描述；区分特征写进各自人物框 |
| 人物看向镜头/朝向不服从 | caption 写了否定句，或没正面写视角 | 改正面视角描述：侧脸 `strict side profile facing X`、背面 `seen from behind`、肩后 `from behind the shoulder`，视线写「looking toward 谁」 |
| 人物变小/构图被拉远（四头身、地面入画） | caption 写了框外的东西（地面、脚、墙角线），或手写了 `full body` / `medium shot` | 删掉框外内容与手写景别；景别改用 `camera` 字段，取景用框尺寸表达 |
| 画面冒出莫名的字 | caption 里有解释句，或招牌允许有字 | 删解释句；招牌写 NO text |
| 文字糊、竖排乱码 | 分辨率不够，或竖排写了阿拉伯数字 | 提高画布档位；数字改汉字 |
| 元素互相抢戏、整屏风格割裂，或版面撑爆 4000 字符 | 每个 `item` 的 caption 写得过长过复杂，重复铺陈画风与繁琐装饰 | 画风/材质/光影/配色统一收进 `summary.caption`（与 `style`）；单个 `items[].caption` 精简为「外形 + 核心区分色/特征 + 必要原文」 |
| 同一种错反复出现 | 种子或从属关系被误读 | 先换种子排除偶然，再按上表定位 |

## 分辨率

字越多、字号越小，越要往上加档，低分辨率下小字会被解码糊掉。少字页 1MP 够用，密排台词页用 2MP 起。
