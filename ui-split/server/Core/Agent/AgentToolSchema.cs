using System;
using System.Collections.Generic;
using System.Linq;
using SpritePipeline.Core.Providers;
using SpritePipeline.Core.UiSplit;

namespace SpritePipeline.Core.Agent;

/// <summary>
/// 工具 schema 的唯一出处（ui-split 裁剪版）。全部工具常驻：每轮随 chat/completions 的 tools 数组整份送达模型，直接按名调用。
/// - skill 读取三件（activate_skill / list_skill_refs / read_skill_ref）+ ask_user；
/// - 从零出图四件（ui_split_new_screen / ui_split_canvas_size / ui_split_layout / ui_split_generate）；
/// - 拆 UI 流水线十六件（ui_split_start … ui_split_finish，服务单源 UiSplitService，screen 身份）。
/// 无子代理变体、无 MCP 变体、无词库枚举输入——schema 纯静态，进程级构建一次缓存。
/// </summary>
public static class AgentToolSchema
{
    /// <summary>tools 数组的工具名（全部常驻，顺序即送给模型的顺序）。</summary>
    public static readonly string[] ToolNames =
    {
        "activate_skill",
        "list_skill_refs",
        "read_skill_ref",
        "ask_user",
        "ui_split_new_screen",
        "ui_split_canvas_size",
        "ui_split_layout",
        "ui_split_generate",
        "ui_split_start",
        "ui_split_status",
        "ui_split_task_status",
        "ui_split_plan",
        "ui_split_view",
        "ui_split_extract",
        "ui_split_edit",
        "ui_split_apply",
        "ui_split_abandon",
        "ui_split_discard",
        "ui_split_fonts",
        "ui_split_text",
        "ui_split_finish",
    };

    // —— 进程级缓存（纯静态输入，构建一次）——

    static readonly object CacheLock = new();
    static Dictionary<string, object>? _fnByName;
    static object[]? _tools;

    /// <summary>全部工具 schema 数组：可直接塞进 chat/completions 的 tools 参数。</summary>
    public static object[] Build()
    {
        EnsureBuilt();
        return _tools!;
    }

    /// <summary>按名取工具的 function 对象（name/description/parameters）；未知名返回 null。</summary>
    public static object? GetFunction(string name)
    {
        EnsureBuilt();
        return _fnByName!.TryGetValue(name, out var fn) ? fn : null;
    }

    /// <summary>从 OpenAI envelope（{type:function, function:{...}}）取工具名。</summary>
    public static string NameOf(object envelope)
        => (string)((IDictionary<string, object>)((IDictionary<string, object>)envelope)["function"])["name"];

    /// <summary>从 OpenAI envelope 取 function 对象（name/description/parameters）。</summary>
    public static object FunctionOf(object envelope)
        => ((IDictionary<string, object>)envelope)["function"];

    static void EnsureBuilt()
    {
        if (_fnByName != null) return;
        lock (CacheLock)
        {
            if (_fnByName != null) return;
            var all = BuildAll();
            _tools = ToolNames.Select(n => all[n]).ToArray();
            _fnByName = ToolNames.ToDictionary(n => n, n => FunctionOf(all[n]));
        }
    }

    static Dictionary<string, object> BuildAll() => new()
    {
        // —— skill 读取（工艺知识的唯一入口；正文不进系统提示，按需现读） ——
        ["activate_skill"] = Fn("activate_skill",
            "读取一份 Skill 的 SKILL.md 正文。系列 skill（有 ref/）的 SKILL.md 只是路由，细则再用 list_skill_refs / read_skill_ref 按需读，不要一次摊开。开工前、换打法前、遇到工具说明给不出的细节时读。",
            Obj(("name", Str("skill 的 name（见系统提示的 Skills 目录）"), true))),
        ["list_skill_refs"] = Fn("list_skill_refs",
            "仅系列 skill：列出其 ref/ 文档树的子目录或文件。path 缺省=ref 根目录。普通 skill 无 ref 时会报错。",
            Obj(
                ("name", Str("skill 的 name"), true),
                ("path", Str("相对 ref/ 根的子路径，不带 ref/ 前缀。例：省略或空=根目录；\"templates\"=ref/templates/。写 \"ref/\" 也会被归一化成根，但规范写法是不带前缀"), false))),
        ["read_skill_ref"] = Fn("read_skill_ref",
            "仅系列 skill：读取 ref/ 下单个文档全文。path 相对 ref/ 根、不带 ref/ 前缀，例：\"02-element-categories.md\"。不知道路径先 list_skill_refs。",
            Obj(
                ("name", Str("skill 的 name"), true),
                ("path", Str("相对 ref/ 根的文件路径（不带 ref/ 前缀），如 03-cutout-prompts.md 或 guides/x.md"), true))),

        // —— 交互追问 ——
        ["ask_user"] = Fn("ask_user",
            "暂停当前 Agent 运行并在独立提问界面向用户提问。只在真正两可、不同理解会做出明显不同结果时用（拆哪个界面、元素怎么归类、要不要放弃某元素、要不要从头来）；答案已经清楚时直接干活，不先问。questions 每题给 2～4 个真正不同的选项，问题、选项名和说明都是直接给用户看的文案，必须让普通人一遍看懂。必须是本次 assistant 响应中唯一的 tool_call。",
            Obj(
                ("proposalBasis", Str("内部校验，不向用户展示：当前已确认的锚点（界面、元素、已定口径）与本题待决定的边界；不得虚构已确认结论"), true),
                ("questions", Arr(Obj(
                    ("question", Str("一句清楚、具体的中文问题；只问一个决策轴"), true),
                    ("options", Arr(Obj(
                        ("label", Str("用户可以直接选择的自然中文短答"), true),
                        ("description", Str("可选的一句自然、清楚的说明，直接说选这个以后会怎样"), false),
                        ("proposalFit", Str("内部校验，不向用户展示：说明本选项怎样符合 proposalBasis"), true)), 2, 4), true)), 1), true))),

        // —— 从零出图（画布尺寸 → 版面 → 生图；生图链路见 UiSplitService.Generate） ——

        ["ui_split_new_screen"] = Fn("ui_split_new_screen",
            "**新建一个界面**。只在本对话还没有界面时用（对话挂在占位上）：建好后本对话改挂到新界面，用户那边会自动切过去；之后的工具不传 screenId 就落到这个新界面。已在某个界面上时不要调（会被拒绝），改为建议用户点顶栏「+界面」新开一个界面、在新界面里重新聊。不要自己编 screenId 去试。之后按用户要的事各自选用：定画布（ui_split_canvas_size）、写版面（ui_split_layout）、出图（ui_split_generate），互不强制先后。参数叫 title（不是 name）。",
            Obj(("title", Str("界面名（必填），让人一眼认出是哪一屏，如「游戏主菜单」。字段名必须是 title，不是 name"), true))),

        ["ui_split_canvas_size"] = Fn("ui_split_canvas_size",
            "改当前界面的画布尺寸（=标注 bbox 的坐标系）。**宽高都必须是 16 的倍数**（生图的硬约束），不合规直接拒绝，并返回上下两个最近合法值，由你选一个重调，**不自动取整**。合法常用尺寸：竖屏 1152×2048 / 720×1280，横屏 2048×1152 / 1280×720，方形 1024×1024；**1920×1080 不合法，用 1920×1088**。别用设备点数（375×812 这类）。画布是 bbox 的坐标参照系，bbox 须落在画布内。生成路线（还没有图）由你按元素清单的需要定画布；导入已有图的路线画布沿用图片尺寸，不用调它。缩小画布不删图层（超出的部分落在画布外，收工时裁掉），图层按 anchor 平移。",
            Obj(
                ("screenId", Str("界面 id；缺省用会话当前界面"), false),
                ("width", Num("画布宽（像素），必须是 16 的倍数（如 1152、720、2048、1280、1024；1920 可以，1080 不行）"), true),
                ("height", Num("画布高（像素），必须是 16 的倍数（如 2048、1280、1152、720、1024；1080 不合法，用 1088）"), true),
                ("anchor", Str("改尺寸时旧内容在新画布里的锚点：center（缺省，居中）| top-left | top | top-right | left | right | bottom-left | bottom | bottom-right"), false))),

        ["ui_split_layout"] = Fn("ui_split_layout",
            "**写或增量修版面**：把结构化 MOSS 版面（MossLayoutDoc）写到界面画布上（框立刻可见），**只写版面，不提交任何生图，不耗算力**。支持二选一（`layout` 与 `ops` 互斥，必须且只能传其一）：" +
            "\n1) **整份写入 `layout`**（结构化 `MossLayoutDoc`，详见 skill moss-layout-json 与 ref/layout-spec.md）：" +
            "根上 `width`/`height`（16 的倍数）+ `summary:{caption,meta?,canvas?,palette?}` + 扁平 `items:[{id?,label,caption,rect:{x,y,w,h},text?,tags?,palette?,note?,size?,font?,role?,shape?,frame?,camera?,bubble?,character?,characterTag?}]`，可选顶层 `style`/`vertical`/`characters`。" +
            "`id` 可省，由后端自动分配稳定唯一 `m01`、`m02`…并在结果中返回；**不再手写** `bbox_coord_space` / `bbox_format` / `[x1,y1,x2,y2]`，由后端纯代码机械翻译为下游 MOSS 协议（自动剥离 `id`/`note`/结构字段）。`label:\"text\"` 必带非空 `text`。" +
            "\n2) **增量调整 `ops`**（`add` / `update` / `move` / `remove` / `reorder` / `canvas` / `summary` / `style` / `vertical` / `characters`）：" +
            "其中 `move: [{ id, up?, down?, left?, right?, dx?, dy?, w?, h?, dw?, dh?, anchor?, align?, relativeTo?, margin?, clamp? }]` 支持按元素 `id` 语义化移动、对齐与缩放，**无需手算坐标、无需重写整份版面**；返回变更前后 `before` → `after` 坐标摘要。" +
            "\n**MOSS 语法硬规**（细则见 moss-layout-json/ref/prompt-craft.md）：caption 全正面描述，严禁否定句、解释/数量管理话术（如 The only character on screen）、防御性取景保证句（only ... visible / fully visible）及框外看不见的内容；同一人物外观全文只写在自己的 character 框（UI 头像栏/信息条等物体框只写物体外观，不重复写人物长相）；景别写 camera 字段、逐字文字放 text 字段、语序先光后物。" +
            "每个 `rect` 必须完整落在 `width`/`height` 之内（左上原点），`caption` 必须非空，否则整次拒绝并说明差在哪。" +
            $"\n**字数上限提醒**：MOSS 提示词上限约 {MossLayoutTranslator.MossPromptCharLimit} 字符（按后端机械翻译后的 JSON 计），写版面时尽量控制在该上限内；超出不会失败或拦截，版面照常落库，写完会返回编译后字数与超限提醒（过长可能导致出图时被厂商截断或拒收）。",
            Obj(
                ("screenId", Str("界面 id；缺省用会话当前界面"), false),
                ("layout", DictArg("全量写入（与 ops 二选一）：结构化 MossLayoutDoc 对象（width/height、summary:{caption,meta?,canvas?,palette?}、items:[{id?,label,caption,rect:{x,y,w,h},text?,tags?,palette?,note?,...}]，可选 style/vertical/characters）；不再手写 bbox_coord_space/bbox_format/bbox，见 skill moss-layout-json"), false),
                ("ops", LayoutPatchOpsSchema(), false))),

        ["ui_split_generate"] = Fn("ui_split_generate",
            "**按界面画布上现有的版面（MOSS layout）出图**：提交生图任务，返回 taskId。只读版面、不收元素清单、不改版面——版面先用 ui_split_layout 写好（画布上能看到框，用户确认后）再调本工具；界面上没有版面会直接拒绝。" +
            "**提交后即停手、不轮询**——生成是几分钟的异步长任务，用户问进度或你回来验收时再查一次。生成的图落地后成为该界面的新版本，之后走既有拆层流程（ui_split_start 起）。" +
            "画布宽高必须是 16 的倍数（1920×1080 不合法，用 1920×1088）；bbox 超出画布的版面会被拒绝，不做静默修正。",
            Obj(
                ("screenId", Str("界面 id；缺省用会话当前界面"), false),
                ("seed", Num("种子"), false),
                ("count", Num("张数（缺省 1）"), false))),

        // —— 拆 UI 流水线（服务单源 UiSplitService，screen 身份）——
        ["ui_split_start"] = Fn("ui_split_start",
            "给一个界面的**当前版本**开拆 UI 作业（一屏进一屏出：每个元素独立成层、背景纯净）。在当前版本的草稿里一步一步做：抠图采用、去字、文字层都是草稿操作栈里的独立一步，过程中不保存、不出版本；收工或停止时整份草稿保存为新版本一次。该版本已有进行中作业=原样返回不新建；已停止的作业=恢复进行。开工时在草稿里复制底图（记一步「进入拆 UI：复制底图」，可撤销）：挖空只作用在新的「工作底图」上，最下面锁定的「原图」层是原始底图、不要改它（对比时可显示它）。restart=true（从头来）只在用户明说要完全重来时用：**必须先向用户说明会丢掉多少改动（草稿步数、其中人工步数）并取得同意**，同意原话写进 restartConfirmation，否则拒绝、什么都不丢。",
            Obj(
                ("screenId", Str("界面 id；缺省用会话当前界面"), false),
                ("start", Str("起点：existing=已有图（默认）"), false),
                ("costConfirmation", Str("开工时与用户确认的扣费口径原话或摘要（逐层抠本地不计费），写进作业记录——之后一路做到底不再逐次请示"), false),
                ("restart", Bool("从头来：true=丢弃该版本当前草稿（人在编辑器里的改动一并丢掉）、旧作业标为已丢弃（不保存、不出版本）、开新作业。不出新版本、不动版本栈。"), false),
                ("restartConfirmation", Str("用户同意丢弃草稿重来的原话（restart=true 时必填；缺失或空白则拒绝）"), false))),

        ["ui_split_status"] = Fn("ui_split_status",
            "查拆 UI 作业：当前阶段 stage（列清单→查漏→对齐框→层级→抠图→文字→收工）与已声明的人工步骤、进度计数（完成/放弃/未做/进行中）、作业状态、每次尝试的抠图/移除结果 variantId 与状态（在抠/失败/待判断/**已失效**/已采用/被新尝试替换/未采用）及两段提示词、每个元素最近一次尝试的**真实任务状态**、每个未做元素当前被谁挡着（从顶往下）与 erasedBy（被抹记录，告知用）。**已失效 = 该元素改过 bbox 或 shape，那次抠图是按旧框切的**：只能重抠，不能采用、不能带着收工。断了续做、换了会话续做、提交后看进度，都靠它。提交抠图/移除后手上没活时，约 10 秒查一次，不要一等几分钟；批量时出一个验收一个。jobId 不给=列这个界面的全部作业。",
            Obj(
                ("screenId", Str("界面 id；缺省用会话当前界面"), false),
                ("jobId", Str("作业 id（ui_split_start 返回）"), false))),

        ["ui_split_task_status"] = Fn("ui_split_task_status",
            "查一次异步任务（生图 / 抠图 / 重绘等）的状态：status（pending / running / downloading / done / failed / cancelled）、失败原因 error、产物类型 mediaKind、提交与结束时间。提交任务后你不会立刻知道成败：任务结束时系统会以 [系统] 闹钟消息叫醒你，那时再汇报结果。用户问「做完没有 / 成了没」时用它查一次，正在跑就如实说在跑，不要因此轮询。只能查本账号名下界面的任务。",
            Obj(("taskId", Str("任务 id（提交工具返回的 taskId，原样带）"), true))),

        ["ui_split_plan"] = Fn("ui_split_plan",
            "写入或调整**拆层的元素清单**（**必须带 jobId**：先 ui_split_start 开工）：增/改/删元素的名称、分类、bbox（原图像素，左上原点）、层级 z（越大越靠上）、图片字的逐字原文 text。bbox 量的是**眼前这张图里元素实际占的位置**（先 ui_split_view 看图，必要时 region 放大），不是 ui_split_layout 版面里的坐标——版面是出图前的意图，生成结果不会照它落位。查漏与对齐 bbox 也用它。调整已有 split 框位置/大小可直接用 `update[].move` 语义移动（`up`/`down`/`left`/`right`/`dx`/`dy`/`w`/`h`/`dw`/`dh`/`anchor`/`align`/`relativeTo`/`margin`/`clamp`，与 `bbox` 互斥），无需手算坐标。bbox 口径：要完整包住元素的真实可见边缘（含属于本体的描边），可以比元素大一两像素，绝不能比元素小、不能切掉元素的任何部分；光晕、外发光、投影不算元素本体，不框进来。清单是 agent 自己写下的计划——后面的几何校验（从顶往下、同作业内同名拒绝、同批框不重叠）都按它判。元素名同时是它图层的名字（元素与图层按名字对应），所以作业内元素名必须唯一，且不能用「原图」「工作底图」。**改 bbox 或 shape 会让该元素之前的抠图结果全部作废**（抠图是按提交那一刻的框切的）：那些尝试变「已失效」、不能采用，已采用的也不能收工，必须用 ui_split_extract 重抠。返回的 staleResults 会点名是哪几个元素；别只改框不重抠。" +
            "\n【add 元素字段，逐个认】name（必填，非空）、category（缺省 other）、bbox（只认 x/y/w/h，别的键都不许放进 bbox）、z（层级，元素字段）、shape（rect|ellipse，元素字段）、text、role、group。认不出的字段、bbox 里多出的键、缺 name 都直接报错。" +
            "\n【正确写法示例】{\"add\":[{\"name\":\"头像外框\",\"category\":\"panel\",\"shape\":\"ellipse\",\"z\":11,\"bbox\":{\"x\":48,\"y\":32,\"w\":64,\"h\":64}}]}" +
            "（z/shape/name/category/role 都和 bbox 同级，写进 bbox 会被拒。）",
            Obj(
                ("screenId", Str("界面 id；缺省用会话当前界面"), false),
                ("jobId", Str("作业 id（ui_split_start 返回）。必填：本工具只写拆层作业里的框（split bbox）"), false),
                ("stageDone", Str("声明完成的人工步骤：omission_check（查漏）| align（对齐框）| layering（层级）。每做完一步带它声明一次；只记录，不判断质量，顺序跳步不拒绝。"), false),
                ("add", Arr(Obj(
                    ("name", Str("元素名（人能看懂，如「金币图标」）"), true),
                    ("category", EnumStr(CategoryDescription, ElementCategories.All.ToArray()), false),
                    ("bbox", Obj(("x", Num("原图像素 x，向右增大"), true), ("y", Num("原图像素 y，向下增大；微调按方向加减，放大图上的偏移先 ÷ scale"), true), ("w", Num("宽"), true), ("h", Num("高"), true)), true),
                    ("shape", Str("形状：rect=方框（缺省）| ellipse=圆形（框内切椭圆，bbox 为正方形即正圆）。圆形按钮/头像框/圆形徽章用 ellipse：遮罩只限圆内，避免方框四角和框内内容被一起抹掉。相交、遮挡等几何判断仍按 bbox 矩形。"), false),
                    ("text", Str("图片字（art_text）必填：逐字原文，多行用 \\n 分行；抠图提示词必须逐字包含每一行。普通文字（text/dynamic_text/dynamic_number）不抠图，原文可选。"), false),
                    ("role", Str("**要取哪一部分**（默认按 category 推断）：glyph=只要字形（剔除底板/图标）| icon=只要图标（剔除底板/文字）| plate=只要底板本体（剔除压在上面的图标与文字）| control=整块控件一起 | subject=主体整体 | background=背景。**默认策略是拆**：一个按钮要分别建「底板」「图标」「文字」三件，各给 role 与自己的 bbox。"), false),
                    ("group", Str("拆分组名：同一个按钮拆出来的几件（底板/图标/文字）填同一个组名，**组内 bbox 允许重叠**；不填则按普通元素校验重叠。"), false),
                    ("z", Num("层级，越大越靠上"), false)), 1), false),
                ("update", Arr(Obj(
                    ("id", Str("元素 id（e01…）"), true),
                    ("name", Str("新名称"), false),
                    ("category", EnumStr(CategoryDescription, ElementCategories.All.ToArray()), false),
                    ("bbox", Obj(("x", Num("原图像素 x，向右增大"), true), ("y", Num("原图像素 y，向下增大；微调按方向加减，放大图上的偏移先 ÷ scale"), true), ("w", Num("宽"), true), ("h", Num("高"), true)), false),
                    ("move", BoxTransformSchema("语义化移动/对齐/缩放（与 bbox 互斥，无需手算坐标）。顺序：① align → ② w/h/dw/dh + anchor → ③ up/down/left/right/dx/dy → ④ 画布边界校验或 clamp"), false),
                    ("shape", Str("新形状：rect（方框）| ellipse（圆形：框内切椭圆）"), false),
                    ("text", Str("图片字（art_text）的逐字原文（多行用 \\n）；改成 art_text 时必须已有或同时给出原文"), false),
                    ("role", Str("新角色（见 add 的 role 枚举）"), false),
                    ("group", Str("新拆分组名"), false),
                    ("z", Num("新层级"), false)), 1), false),
                ("remove", Arr(Str("要删除的元素 id"), 1), false))),

        ["ui_split_view"] = Fn("ui_split_view",
            "把图摆好给模型看（图直接作为 image 内容块出现在本结果里，当轮就能看到）。mode：source=原图整张或指定区域放大（看图标元素，开工原图）；background=**当前草稿底图**整张或指定区域放大（已采用的贴回都在里面，看现状用它，不是开工原图；region 规则同 source）；boxes=原图上画所有 bbox 的框和编号（找漏掉的元素；圆形元素画成椭圆；可带 region 只看一块并放大）；crops=按 bbox 逐个裁下放大拼成网格（取开工原图，**预裁剪检查**；裁片只看得到框内，框外漏掉的要靠 boxes+region 逐块查；每张网格最多 16 格（4×4），一次调用最多附 2 张，多于 32 个元素用 page 续取）；compare=某元素四格并排（第一格=该次尝试送进工作流的底图，**不是开工原图**；第二格抠图结果棋盘格底；第三格透明通道灰度；第四格=移除后的底图；**采用前就能看**）；recompose=全部图层叠回与原图并排（收工验收）；text=原图文字与文字控件渲染并排。坐标一律原图像素，看缩放图按返回的比例换算：区域放大时换算为 (原图坐标 - region 原点) × scale。",
            Obj(
                ("screenId", Str("界面 id；缺省用会话当前界面"), false),
                ("jobId", Str("作业 id"), false),
                ("mode", Str("source/boxes/crops/compare/recompose/text/background"), true),
                ("region", RegionSchema("source/boxes 可选：只看这块原图（原图像素）。区域会等比放大到长边接近视图上限，倍数封顶 8 倍；区域外的内容不出现。不带则为整张原图（source 只缩不放，boxes 整屏）。"), false),
                ("elementId", Str("mode=compare 时必填：看哪个元素"), false),
                ("variantId", Str("mode=compare（指定抠图变体）"), false),
                ("layerId", Str("mode=text 时必填：文字图层 id"), false),
                ("page", Num("crops 续取页码（0 起）：每页 32 个元素，一次调用返回这一页的 2 张网格；返回里 remainingPages 为还剩几页"), false))),

        ["ui_split_extract"] = Fn("ui_split_extract",
            "抠元素（=编辑器的「AI 移除拆图」）：从当前底图上移除该元素，同时抠出原生高清的透明图，去背景和放大都由它承载。**一个元素一个独立任务**，一次调用可提交一批（elements 数组）。`removeCropExpand` / `cutoutCropExpand` 可分别覆盖本次调用的移除链 / 抠图链蒙版外扩系数；省略时保留工作流模板值。先后约束在这里校验：被上层挡着的拒绝并点名（从顶往下）；元素框（自身 bbox）不重叠就可以同批提交，框重叠（框套内容等）的拒绝并点名，按从顶往下分开提交。提交 = 交给显卡排队；你不用停下来等：继续处理已出来的结果（compare 看、合格就采用）和不占显卡的活，出一个看一个。元素所在区域若已被前面采用的元素清过（被抹），结果里 warning 告知（输入仍是当前底图）；要保留它就重抠抹掉它的那个元素，并在移除提示词里按固定句式写明（移除图像中的绿色区域中的<上层>）。**普通重抠已采纳元素**（默认，不传 rebuildRemovals）：直接按该元素上次采纳前的底图快照重跑（不再因为上方有已采纳元素就强迫走重建链，也不再因半屏窗口静默切智能重建）。**显式智能重建链**（可选传 rebuildRemovals）：仅用于「移除上层元素 A 时，对下层元素 B 区域的修补结果质量没达标（B 被修坏/失真），而 B 已经抠过采纳了，需要回到原图重跑移除上层 A 修好 B、再重新抠出正确的 B」这一特殊场景；此时该次调用只能单独提交 B 并显式传入 rebuildRemovals 给出链上各上层元素的移除提示词（缺失、多余、重复都会被拒绝并列出应给的元素；移除只用于重建画面，不进待审、不改工作背景图层）。",
            Obj(
                ("screenId", Str("界面 id；缺省用会话当前界面"), false),
                ("jobId", Str("作业 id"), false),
                ("removeCropExpand", Num("本次调用移除链的遮罩扩大倍率（遮罩 = 拆层框以中心放大 ×倍率，1.2 = 每边各多 10%；云端魔搭拆图生效，遮罩区也是羽化贴回的范围）；按区间校验；省略=默认 1.2"), false),
                ("cutoutCropExpand", Num("本次调用抠图链的遮罩扩大倍率（同上：遮罩区送模型，拆层框是抠图智能图层的等效矩形）；按区间校验；省略=默认 1.2"), false),
                ("elements", Arr(Obj(
                    ("id", Str("元素 id（清单里的 e01…）"), true),
                    ("prompt", Str("抠图提示词（必填，不得为空），**照四段标准句式写整句**，按序逗号串接：" +
                        "①「抠出【<点名的对象>】」（必填）；②「，移除<贴身杂物>」（可选：和主体贴得很近但不要的东西，紧跟【】后点名它，没有就不写）；" +
                        "固定后缀「保持原有位置、比例、视角、颜色、材质和未遮挡细节不变，输出透明背景PNG。」（必带）。" +
                        "UI 拆层是先排遮挡层级、再从顶往下抠的，上层已抠走并从底图移除，轮到某元素时上面已无遮挡物，**默认不写「移除背景和所有外部遮挡物，补全…」**；只有看图确认还有东西盖在该元素上（清单刻意不抠的遮罩等）才加，并写明「只补全被<上层>挡住的那一小块，不要向外延伸」。" +
                        "**「输出透明背景PNG」必须保留**——漏了，抠出来的图就没有透明背景（整块不透明），只能重抠。" +
                        "【】里点名具体对象和特征、写清只要哪一个（如「单个方形格框，只有这一格；不含相邻格子和外面的底板」），禁止「主体」「本体」「元素」这类模糊词；" +
                        "有光晕时追加「只保留<点名的对象>，不要它周围的光晕、外发光、辉光或投影」。" +
                        "图片字（art_text）必须逐字包含清单里登记的原文每一行。普通文字（text/dynamic_text/dynamic_number）不能抠图，会被拒绝：走 ui_split_edit 移除 → ui_split_text 建文字图层。"), true),
                    ("removePrompt", Str("移除提示词：仅两条合法句式，不要自由发挥。1) 留空=后端自动填「移除图像中的绿色区域」（默认，适合简单物品或不可辨识物体，无需额外强调）；2) 「移除图像中的绿色区域中的<对象>」（适合复杂对象、多个可辨识物体、框套内容保留下层，或做修改替换；纯移除不需要描述背景，生图模型会自己推理）。禁止自由长句（如「去掉X保留Y补成Z」）。与 prompt 是两段，分别记录。"), false)), 1), true),
                ("rebuildRemovals", Arr(Obj(
                    ("elementId", Str("可选，显式启用智能重建链时必填（普通重抠不要传）：仅用于移除上层元素 A 时对下层元素 B 区域的修补质量没达标（B 被修坏/失真）、且 B 已抠过采纳，需回原图重跑移除上层 A 修好 B 再重抠 B 的场景；填写移除链上的上层元素 id（须与链一致，不缺不多）"), true),
                    ("removePrompt", Str("该上层元素的移除提示词（空=纯移除；只用于重建画面，不进待审、不改工作背景图层）"), false)), 0), false))),

        ["ui_split_edit"] = Fn("ui_split_edit",
            "针对性处理（=编辑器的「AI 局部编辑」）：作用于底图某个区域或某个元素范围。**prompt 空 = 移除**（去字、去残留）；有提示词 = 局部修改。产物是新底图（异步任务），完成后 ui_split_apply 不带 elementId 换底图。",
            Obj(
                ("screenId", Str("界面 id；缺省用会话当前界面"), false),
                ("jobId", Str("作业 id"), false),
                ("elementId", Str("按元素的 bbox 圈范围（与 bbox 二选一）"), false),
                ("bbox", Obj(("x", Num("x"), true), ("y", Num("y"), true), ("w", Num("宽"), true), ("h", Num("高"), true)), false),
                ("prompt", Str("编辑提示词；空=移除"), false),
                ("shape", Str("按 bbox 圈范围时的遮罩形状：rect（缺省）| ellipse（圆形，遮罩只限圆内）。按 elementId 时取该元素自己的形状，不用这个。"), false),
                ("steps", Num("步数（缺省模板值）"), false),
                ("seed", Num("种子"), false))),

        ["ui_split_apply"] = Fn("ui_split_apply",
            "采用某次结果。**强验证（硬前提）**：采用前这一次结果必须先被看过——带 elementId 的抠图结果要先 `ui_split_view mode=compare elementId=…` 看过**这一次**的抠图产物（别的尝试的查看不顶替）。没看过 = 工具直接拒绝并告知先看哪个。带 elementId：所有采纳走同一条规则（不区分首采/二采或回采历史）——若本元素曾写过工作背景图层则先平滑撤销上次写入，再按发图同源的移除外扩框（RemoveMask）平滑贴回新移除结果，最后在「本次改动 ∩ 其它已采纳元素领域 − 本元素自身轮廓」上保回当前干净的工作背景图层（绝不翻历史快照，不按 z 分楼层，智能图层高清像素自动按画布落位框缩放对齐）；抠图落成或替换智能图层、整步记进当前版本草稿（可撤销），元素标完成。结果相对输入没有任何改动 = 报错，不整张替换。不带 elementId：把 taskId 的整图产物换成本作业底图（局部编辑整图）。",
            Obj(
                ("screenId", Str("界面 id；缺省用会话当前界面"), false),
                ("jobId", Str("作业 id"), false),
                ("elementId", Str("元素 id（给了=元素采用；不给=底图采用）"), false),
                ("taskId", Str("关联任务号（extract/edit 的任务）"), false),
                ("variantId", Str("直接采用一个既有变体——与 taskId 二选一"), false))),

        ["ui_split_abandon"] = Fn("ui_split_abandon",
            "放弃一个元素：记下原因，不卡后面的。某个元素试了几次仍不行就不试了、继续下一个，最后如实汇报放弃清单与原因。",
            Obj(
                ("screenId", Str("界面 id；缺省用会话当前界面"), false),
                ("jobId", Str("作业 id"), false),
                ("elementId", Str("元素 id"), true),
                ("reason", Str("为什么放弃（事后要能看懂）"), true))),

        ["ui_split_discard"] = Fn("ui_split_discard",
            "清掉一个元素多余的「待审候选」（等同用户在待审里点驳回）：只把这次抠图结果标成已驳回、退出待审，**不动元素状态，已采用的结果原样保留**——所以已采用（done）的元素也能清（ui_split_abandon 不行：放弃会作废已采用的结果）。典型场景：同一元素提交了几版，采用其中一版后，另一版的结果还挂在待审里。想换上那一版用 ui_split_apply；不要的才 discard。已驳回的结果不能再被采用，要的话重抠。",
            Obj(
                ("screenId", Str("界面 id；缺省用会话当前界面"), false),
                ("jobId", Str("作业 id"), false),
                ("elementId", Str("元素 id"), true),
                ("taskId", Str("要清的那次尝试的任务号（缺省=该元素最近一次尝试，待审里挂着的就是它）"), false))),

        ["ui_split_fonts"] = Fn("ui_split_fonts",
            "查字体清单：系统字体族名 + 用户上传的字体名（systemFonts / userFonts）。挑 ui_split_text 的 font 字段前先调它，font 只能从这里挑名字；找不到接近的就放弃该元素并如实说明。",
            Obj()),

        ["ui_split_text"] = Fn("ui_split_text",
            "建或改文字图层（非艺术字用文字控件还原，不靠生图）。文字框：x/y 左上角、w/h 框宽高（不给 w/h = 按墨迹尺寸）；缺省分量取关联元素的 bbox（给了 elementId 时）。" +
            "对齐：hAlign（left/center/right）与 vAlign（top/middle/bottom）分开设，按**笔画实际边缘**对齐到框内对应位置；多行时整块墨迹在框内按两向对齐，行与行之间按 hAlign。" +
            "字号 fontSize 必填：像素字号（SKFont size），**不等于框高**——数字字形约为字号的 0.7、汉字约 0.9；不要自己估，按返回的 fit.inkW/inkH 与框对比后调。不自动定字号。" +
            "超框不自动缩放：返回 fit（墨迹与框的尺寸，各方向超出像素），超框就调字号或框后重建。" +
            "其它：字体（先调 ui_split_fonts 看可用清单）、填充、描边、外发光、投影、粗体、斜体、字距（em）、行距（倍数）、不透明度。效果：填充与描边都可以是纯色或渐变；绘制顺序固定为 投影→外发光→描边→填充。" +
            "改完 ui_split_view mode=text 与原字并排比对，不满意调属性重来。字体实在找不到接近的就放弃该元素并如实说明。",
            Obj(
                ("screenId", Str("界面 id；缺省用会话当前界面"), false),
                ("jobId", Str("作业 id"), false),
                ("content", Str("文字内容（逐字抄准原图；多行用换行）"), true),
                ("font", Str("字体名（系统字体或用户上传）"), false),
                ("fontSize", Num("字号（像素，必填；不等于框高，按 fit 调）"), true),
                ("fill", TextPaintSchema("填充"), false),
                ("stroke", Obj(
                    ("width", Num("描边粗细 px；0=无描边"), true),
                    ("fill", TextPaintSchema("描边颜色/渐变"), false)), false),
                ("glow", Obj(
                    ("color", Str("外发光颜色 #RRGGBB，缺省白"), false),
                    ("size", Num("外发光大小 px（模糊半径）；0=关"), true),
                    ("opacity", Num("外发光不透明度 0..1，缺省 1"), false)), false),
                ("shadow", Obj(
                    ("color", Str("投影颜色 #RRGGBB，缺省黑"), false),
                    ("offsetX", Num("投影 x 偏移 px，正=右"), false),
                    ("offsetY", Num("投影 y 偏移 px，正=下"), false),
                    ("blur", Num("投影模糊半径 px；0=硬投影"), false),
                    ("opacity", Num("投影不透明度 0..1，缺省 1"), false)), false),
                ("bold", Bool("粗体"), false),
                ("italic", Bool("斜体"), false),
                ("letterSpacing", Num("字距（em）"), false),
                ("lineHeight", Num("行距（倍数）"), false),
                ("hAlign", Str("墨迹相对文字框的水平对齐 left/center/right（多行时也是行间对齐）"), false),
                ("vAlign", Str("墨迹相对文字框的垂直对齐 top/middle/bottom（按笔画边缘）"), false),
                ("opacity", Num("不透明度 0..1"), false),
                ("layerId", Str("要改的文字图层 id（一般不用）。不给时按元素名找：恰好一个同名文字层就原地更新，否则新建一层"), false),
                ("elementId", Str("必填：这个文字层对应的清单文字元素 id。文本框缺省就是该元素的 bbox；层级按它"), true),
                ("x", Num("文字框左上角 x（原图像素；缺省按元素 bbox）"), false),
                ("y", Num("文字框左上角 y（缺省按元素 bbox）"), false),
                ("w", Num("文字框宽（缺省按元素 bbox；都没有则按墨迹宽）"), false),
                ("h", Num("文字框高（缺省按元素 bbox；都没有则按墨迹高）"), false),
                ("z", Num("层级"), false),
                ("name", Str("图层名：不给=元素名（关联元素时）"), false))),

        ["ui_split_finish"] = Fn("ui_split_finish",
            "收工：作业标完成，把当前版本的草稿整份保存为新版本一次（返回 committedVariantId；草稿无改动则不出版本），并返回汇总（完成哪些、放弃了哪些及原因）。全部元素走完（完成或放弃）才能收。**已采用的元素若改过 bbox/shape，它的落层是按旧框切的，收工会被拒绝并点名**——先重抠再收。收工前必须：ui_split_view mode=recompose 看叠回、确认背景纯净、确认图标无光晕。",
            Obj(
                ("screenId", Str("界面 id；缺省用会话当前界面"), false),
                ("jobId", Str("作业 id"), false))),
    };

    // —— schema 原语（与老仓库同形）——

    static object Fn(string name, string description, object parameters)
        => new SortedDictionary<string, object>
        {
            ["type"] = "function",
            ["function"] = new SortedDictionary<string, object>
            {
                ["name"] = name,
                ["description"] = description,
                ["parameters"] = parameters,
            },
        };

    /// <summary>文字画笔（填充/描边颜色）schema：纯色 或 线性渐变（至少两段色）。</summary>
    static object TextPaintSchema(string what) => Obj(
        ("type", EnumStr($"{what}类型：solid=纯色（用 color）；linear=线性渐变（用 angle + stops）", "solid", "linear"), true),
        ("color", Str("纯色时的颜色 #RRGGBB（或 #RRGGBBAA）"), false),
        ("angle", Num("渐变角度（度），屏幕坐标：0=从左到右，90=从上到下；缺省 90"), false),
        ("stops", Arr(Obj(
            ("offset", Num("色段位置 0..1，逐段递增"), true),
            ("color", Str("该段颜色 #RRGGBB"), true)), 2, 16), false));

    static object Str(string description)
        => new SortedDictionary<string, object> { ["type"] = "string", ["description"] = description };

    /// <summary>元素分类的含义（enum 值表单源在 <see cref="ElementCategories"/>；这里只写每类一句话）。</summary>
    const string CategoryDescription =
        "元素分类（缺省 other）。text=纯静态文字（标题、说明，移除后用文字图层）| dynamic_text=会变的文字（玩家名、任务描述，同 text）" +
        "| dynamic_number=会变的数字（金币、等级，同 text）| art_text=艺术字，文字本身是画出来的有装饰（抠图，必须带 text 原文）" +
        "| icon=小而独立的功能符号（金币、齿轮、箭头）| ui=按钮底、滑块、勾选框等控件外形 | panel=装着别的元素的框、板、容器" +
        "| character=立绘、机体、NPC | avatar=头像框里的脸（框与脸分开，框用 panel 或 ui）| progress=条状进度指示的空槽" +
        "| other=说不清是什么（按图片抠，name 写清是什么）。不在枚举里的值一律拒绝。";

    static object EnumStr(string description, params string[] values)
    {
        // 空 values 时不发 enum 键：llama.cpp 等按 schema 严格校验的后端会整单拒绝 enum: []（500）。
        var prop = new SortedDictionary<string, object>
        {
            ["type"] = "string",
            ["description"] = description,
        };
        if (values.Length > 0) prop["enum"] = values;
        return prop;
    }

    static object Num(string description)
        => new SortedDictionary<string, object> { ["type"] = "number", ["description"] = description };

    static object Bool(string description)
        => new SortedDictionary<string, object> { ["type"] = "boolean", ["description"] = description };

    static object Arr(object items)
        => new SortedDictionary<string, object> { ["type"] = "array", ["items"] = items };

    static object Arr(object items, int minItems, int maxItems)
        => new SortedDictionary<string, object>
        {
            ["type"] = "array",
            ["items"] = items,
            ["minItems"] = minItems,
            ["maxItems"] = maxItems,
        };

    static object Arr(object items, int minItems)
        => new SortedDictionary<string, object>
        {
            ["type"] = "array",
            ["items"] = items,
            ["minItems"] = minItems,
        };

    /// <summary>语义化几何变换 BoxTransform 字段组（单源：供 ui_split_layout ops.move 与 ui_split_plan update[].move 共用）。</summary>
    static (string name, object schema, bool required)[] BoxTransformProps() => new (string, object, bool)[]
    {
        ("up", Num("上移像素（y 减，正整数）"), false),
        ("down", Num("下移像素（y 加，正整数）"), false),
        ("left", Num("左移像素（x 减，正整数）"), false),
        ("right", Num("右移像素（x 加，正整数）"), false),
        ("dx", Num("水平位移像素（正=右，负=左）"), false),
        ("dy", Num("垂直位移像素（正=下，负=上）"), false),
        ("w", Num("目标绝对宽（像素，须 >0）"), false),
        ("h", Num("目标绝对高（像素，须 >0）"), false),
        ("dw", Num("宽度增量像素（正=加宽，负=变窄）"), false),
        ("dh", Num("高度增量像素（正=增高，负=变矮）"), false),
        ("anchor", EnumStr("缩放锚点（缺省 top-left）",
            "top-left", "top", "top-right", "left", "center", "right", "bottom-left", "bottom", "bottom-right"), false),
        ("align", EnumStr("对齐方式（缺省相对画布；给了 relativeTo 则相对该元素）。above/below/left-of/right-of 必须带 relativeTo",
            "left", "right", "top", "bottom", "center-x", "center-y", "center", "above", "below", "left-of", "right-of"), false),
        ("relativeTo", Str("参考元素 id（如 m01 或 e01）；align 为 above/below/left-of/right-of 时必填"), false),
        ("margin", Num("对齐或相对定位时的间距像素（缺省 0）"), false),
        ("clamp", Bool("超出画布边界时是否贴边钳制进画布（缺省 false，越界报错）"), false),
    };

    /// <summary>语义化几何变换对象 schema（供 ui_split_plan update[].move 使用）。</summary>
    static object BoxTransformSchema(string description)
    {
        var schema = (SortedDictionary<string, object>)Obj(BoxTransformProps());
        schema["description"] = description;
        return schema;
    }

    /// <summary>MOSS 版面增量操作 ops schema（供 ui_split_layout 使用，与 layout 互斥）。</summary>
    static object LayoutPatchOpsSchema()
    {
        var moveProps = new List<(string, object, bool)>
        {
            ("id", Str("目标元素 id（如 m01）"), true),
        };
        moveProps.AddRange(BoxTransformProps());

        var rectReq = RegionSchema("元素左上原点像素矩形 {x, y, w, h}（须完整落在画布内）");

        var schema = (SortedDictionary<string, object>)Obj(
            ("add", Arr(Obj(
                ("id", Str("可选稳定元素 id；省略时后端自动分配 m01/m02…"), false),
                ("label", EnumStr("元素类型：object | character | text", "object", "character", "text"), true),
                ("caption", Str("正面外观描述（必填）"), true),
                ("rect", rectReq, true),
                ("text", Str("label=\"text\" 必填：要渲染的逐字原文（换行写 \\n）"), false),
                ("tags", Arr(Str("补充标签")), false),
                ("palette", Arr(Str("配色十六进制色值")), false),
                ("note", Str("中文备注（仅展示在框上，不进模型提示词）"), false),
                ("size", Num("可选字号/尺寸标记"), false),
                ("font", Str("字块字体预设"), false),
                ("role", Str("分格标记，如 panel"), false),
                ("shape", Str("分格形状预设"), false),
                ("frame", Str("分格边框预设"), false),
                ("camera", Str("机位景别预设（eye/high/low/wide/medium/close/xclose/ots/dutch）"), false),
                ("bubble", Str("字块气泡预设"), false),
                ("character", Str("关联角色名"), false),
                ("characterTag", Str("关联角色标签"), false)), 1), false),
            ("update", Arr(Obj(
                ("id", Str("要修改的元素 id（如 m01）"), true),
                ("label", EnumStr("新类型：object | character | text", "object", "character", "text"), false),
                ("caption", Str("新外观描述"), false),
                ("rect", rectReq, false),
                ("text", Str("新逐字原文"), false),
                ("tags", Arr(Str("新补充标签（空数组=清空）")), false),
                ("palette", Arr(Str("新配色（空数组=清空）")), false),
                ("note", Str("新中文备注（空串=清空）"), false),
                ("size", Num("新字号/尺寸标记"), false),
                ("font", Str("新字体预设（空串=清空）"), false),
                ("role", Str("新分格标记（空串=清空）"), false),
                ("shape", Str("新分格形状（空串=清空）"), false),
                ("frame", Str("新分格边框（空串=清空）"), false),
                ("camera", Str("新机位景别（空串=清空）"), false),
                ("bubble", Str("新气泡预设（空串=清空）"), false),
                ("character", Str("新角色名（空串=清空）"), false),
                ("characterTag", Str("新角色标签（空串=清空）"), false)), 1), false),
            ("move", Arr(Obj(moveProps.ToArray()), 1), false),
            ("remove", Arr(Str("要删除的元素 id（如 m03）"), 1), false),
            ("reorder", Arr(Str("重排后的全部元素 id 完整序列"), 1), false),
            ("canvas", Obj(
                ("width", Num("新画布宽（16 的倍数）"), true),
                ("height", Num("新画布高（16 的倍数）"), true)), false),
            ("summary", Obj(
                ("caption", Str("新的整图连贯描述"), false),
                ("meta", Arr(Str("体裁标签")), false),
                ("canvas", Str("画布结构：single | multi_panel | collage"), false),
                ("palette", Arr(Str("全局配色十六进制数组")), false)), false),
            ("style", Str("整页画风预设（空串=清空）"), false),
            ("vertical", Bool("气泡排版：true=竖排，false=横排"), false),
            ("characters", Arr(Str("角色表条目（空数组=清空）")), false));
        schema["description"] = "增量修改与语义移动（与 layout 二选一）：只传要改的部分，无需重写整份版面。支持 add / update / move / remove / reorder / canvas / summary / style / vertical / characters；move 支持按 id 直接用 up/down/left/right/dx/dy/w/h/dw/dh/anchor/align/relativeTo/margin/clamp 语义化调整位置与尺寸。";
        return schema;
    }

    /// <summary>开放 object 参数（字段结构由 description 与服务端校验约定，如版面 layout）。</summary>
    static object DictArg(string description)
        => new SortedDictionary<string, object> { ["type"] = "object", ["description"] = description };

    /// <summary>矩形区域参数（x/y/w/h 原图像素），带说明。</summary>
    static object RegionSchema(string description)
    {
        var schema = (SortedDictionary<string, object>)Obj(
            ("x", Num("x"), true), ("y", Num("y"), true), ("w", Num("宽"), true), ("h", Num("高"), true));
        schema["description"] = description;
        return schema;
    }

    static object Obj(params (string name, object schema, bool required)[] props)
    {
        var properties = new SortedDictionary<string, object>();
        var required = new List<string>();
        foreach (var (name, schema, req) in props)
        {
            properties[name] = schema;
            if (req) required.Add(name);
        }
        return new SortedDictionary<string, object>
        {
            ["type"] = "object",
            ["properties"] = properties,
            ["required"] = required,
        };
    }

}
