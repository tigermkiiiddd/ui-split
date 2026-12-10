using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using SpritePipeline.Core.Agent;
using Xunit;

namespace UiSplitServer.Tests;

/// <summary>
/// Skill 层回归（2026-11-29 移植；2026-11-30 增补 ui-design）：
/// 1) 目录只认 &lt;ui-split&gt;/config/agent_skills，真实装载 3 个 skill（ui-split-pipeline、moss-layout-json 系列 skill + ui-design 普通 skill）；
/// 2) system 提示只带 name+description，**不带正文**（用户口定：工艺知识走 skill 现读，不内联进提示词）；
/// 3) ref 读取：list 出系列 skill 的细则、read 拿得到正文；
/// 4) 路径穿越/绝对路径一律拒绝（安全关键，不许放宽）；
/// 5) system 提示跨次拼装逐字节稳定（前缀缓存友好）。
/// </summary>
public class AgentSkillCatalogTest
{
    /// <summary>
    /// ui-split 应用根：从**测试程序集**所在目录向上找含 "server/" 与 "config/agent_skills" 的 ui-split 目录。
    /// 不能用 Options.ResolveRoot()——xunit console 宿主下 AppContext.BaseDirectory 是 nuget 包目录，
    /// 那会解析到不存在的 config（Options.ResolveRoot 的 exe-同级 www 判据在 dotnet run / Docker 下才成立）。
    /// </summary>
    static string UiSplitRoot()
    {
        for (var probe = new DirectoryInfo(Path.GetDirectoryName(typeof(AgentSkillCatalogTest).Assembly.Location)!);
             probe != null;
             probe = probe.Parent)
        {
            var candidate = Path.GetFullPath(Path.Combine(probe.FullName, "ui-split"));
            if (Directory.Exists(Path.Combine(candidate, "server"))
                && Directory.Exists(Path.Combine(candidate, "config", "agent_skills")))
                return candidate;
            if (Directory.Exists(Path.Combine(probe.FullName, "server"))
                && Directory.Exists(Path.Combine(probe.FullName, "config", "agent_skills")))
                return probe.FullName;
        }
        throw new InvalidOperationException(
            $"找不到 ui-split 应用根（测试程序集目录: {Path.GetDirectoryName(typeof(AgentSkillCatalogTest).Assembly.Location)}）");
    }

    static AgentSkillCatalog LoadCatalog() => AgentSkillCatalog.LoadFromRoot(UiSplitRoot());

    [Fact]
    public void Catalog_Loads_UiSplitPipelineAndMossLayoutSkills()
    {
        var catalog = LoadCatalog();
        Assert.Equal(3, catalog.Count);

        var uiDesign = catalog.TryGet(AgentSystemPrompt.UiDesignSkillName);
        Assert.NotNull(uiDesign);
        Assert.Equal("ui-design", uiDesign!.Name);
        Assert.False(uiDesign.HasRefTree, "ui-design 是单文件普通 skill，不带 ref/");
        Assert.Contains("触发", uiDesign.Description);
        Assert.DoesNotContain("\n", uiDesign.Description);
        Assert.StartsWith("# 游戏 UI 设计规范", uiDesign.Body);
        Assert.False(uiDesign.Body.Contains("name: ui-design", StringComparison.Ordinal), "正文不应残留 frontmatter");

        var moss = catalog.TryGet("moss-layout-json");
        Assert.NotNull(moss);
        Assert.Equal("moss-layout-json", moss!.Name);
        Assert.True(moss.HasRefTree, "moss-layout-json 应带 ref/ 细则树");
        Assert.Contains("ui_split_layout", moss.Body);
        Assert.Contains("ui_split_generate", moss.Body);

        var skill = catalog.TryGet(AgentSystemPrompt.UiSplitSkillName);
        Assert.NotNull(skill);
        Assert.Equal("ui-split-pipeline", skill!.Name);
        Assert.True(skill.HasRefTree, "ui-split-pipeline 应带 ref/ 细则树");
        Assert.False(string.IsNullOrWhiteSpace(skill.Description));
        // frontmatter 的 description 是多行块（>-），解析后应拼成一行且带触发说明
        Assert.Contains("触发", skill.Description);
        Assert.DoesNotContain("\n", skill.Description);
        // 正文去掉 frontmatter 后从一级标题开始
        Assert.StartsWith("# 拆 UI 流水线", skill.Body);
        Assert.False(skill.Body.Contains("name: ui-split-pipeline", StringComparison.Ordinal), "正文不应残留 frontmatter");
        // 2026-11-29 定稿：拆层 skill 不再催开工（图到手只在用户要拆时开工，出图后停下问）；从零出图归 moss-layout-json。
        Assert.DoesNotContain("一路做到底", skill.Body);
        Assert.DoesNotContain("直接按对应路线开工", skill.Body);
        Assert.DoesNotContain("图到手后先", skill.Body);
        Assert.DoesNotContain("elements", skill.Body.Split("## 抠图提示词")[0]); // 旧的生图入参口径已删
        Assert.Contains("从零设计一屏", skill.Description);
        Assert.Contains("从零", moss.Description);
    }

    [Fact]
    public void BuildSystemPromptSection_ListsNameAndDescription_ButNotBody()
    {
        var catalog = LoadCatalog();
        var section = catalog.BuildSystemPromptSection();

        Assert.Contains("ui-split-pipeline", section);
        Assert.Contains("ui-design", section);
        Assert.Contains("moss-layout-json", section);
        Assert.Contains("[系列]", section);
        Assert.Contains("activate_skill", section);
        Assert.Contains("list_skill_refs", section);
        Assert.Contains("read_skill_ref", section);

        var skill = catalog.TryGet(AgentSystemPrompt.UiSplitSkillName)!;
        var uiDesign = catalog.TryGet(AgentSystemPrompt.UiDesignSkillName)!;
        // 只取正文里的一句独有长句做断言：整篇正文（88K 的 SKILL.md）绝不能出现在提示词里
        Assert.False(section.Contains(skill.Body, StringComparison.Ordinal), "skill 正文不得进系统提示");
        Assert.False(section.Contains(uiDesign.Body, StringComparison.Ordinal), "ui-design 正文不得进系统提示");
        Assert.False(section.Contains("## 交付标准", StringComparison.Ordinal), "skill 正文小标题不得进系统提示");
        Assert.False(section.Contains("## 置顶硬规", StringComparison.Ordinal), "ui-design 正文小标题不得进系统提示");
        Assert.True(section.Length < 2000, $"目录段应只有 name+description，实际 {section.Length} 字符");
    }

    [Fact]
    public void UiSplitSkill_CoordinateSection_PinsAxisDirectionAndScaleFormula()
    {
        var body = LoadCatalog().TryGet(AgentSystemPrompt.UiSplitSkillName)!.Body;
        Assert.Contains("y 向下增大", body);
        Assert.Contains("原图坐标 = sourceRect 起点 + 放大图上的像素位置 ÷ scale", body);
        // 微调允许增量（看小块 region 即可）；禁止要求每次都重量绝对坐标
        Assert.DoesNotContain("不用「往哪边挪多少」的增量", body);
        Assert.DoesNotContain("改框重新量绝对坐标", body);
    }

    [Fact]
    public void CutoutTemplate_DefaultOmitsOccluderSegment_InRefAndSkillAndToolSchema()
    {
        // UI 拆层先排遮挡层级再从顶往下抠，上层已移除 → 默认不写③补全段
        var catalog = LoadCatalog();
        var (ref03, err) = catalog.ReadRef(AgentSystemPrompt.UiSplitSkillName, "03-cutout-prompts.md");
        Assert.Null(err);
        Assert.Contains("默认不写③", ref03);
        Assert.Contains("抠出【<对象>】，移除<贴身杂物>（没有就不写），保持原有位置、比例、视角、颜色、材质和未遮挡细节不变，输出透明背景PNG。", ref03);
        Assert.Contains("默认不写", catalog.TryGet(AgentSystemPrompt.UiSplitSkillName)!.Body);
    }

    [Fact]
    public void ListRefs_ReturnsFourRefDocs()
    {
        var catalog = LoadCatalog();
        var (entries, err) = catalog.ListRefs(AgentSystemPrompt.UiSplitSkillName);
        Assert.Null(err);
        Assert.NotNull(entries);
        Assert.Equal(4, entries!.Count);
        Assert.All(entries, e => Assert.Equal("file", e.Kind));

        var paths = entries.Select(e => e.Path).OrderBy(p => p, StringComparer.Ordinal).ToArray();
        Assert.Equal(new[]
        {
            "02-element-categories.md",
            "03-cutout-prompts.md",
            "04-text-layer.md",
            "05-failure-modes.md",
        }, paths);
    }

    [Fact]
    public void ListRefs_MossLayout_ReturnsFourRefDocs()
    {
        var catalog = LoadCatalog();
        var (entries, err) = catalog.ListRefs("moss-layout-json");
        Assert.Null(err);
        Assert.Equal(new[]
        {
            "adult-manga.md",
            "comic-panels.md",
            "layout-spec.md",
            "prompt-craft.md",
        }, entries!.Select(e => e.Path).OrderBy(p => p, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void ReadRef_ReturnsContent_AndRejectsDirectoryAndMissing()
    {
        var catalog = LoadCatalog();

        var (content, err) = catalog.ReadRef(AgentSystemPrompt.UiSplitSkillName, "02-element-categories.md");
        Assert.Null(err);
        Assert.NotNull(content);
        Assert.Contains("# 元素分类表与各类处理方式", content);

        // path 是目录 → 提示改用 list_skill_refs
        var (dirContent, dirErr) = catalog.ReadRef(AgentSystemPrompt.UiSplitSkillName, "");
        Assert.Null(dirContent);
        Assert.False(string.IsNullOrEmpty(dirErr));

        var (missingContent, missingErr) = catalog.ReadRef(AgentSystemPrompt.UiSplitSkillName, "nope.md");
        Assert.Null(missingContent);
        Assert.Contains("文件不存在", missingErr);

        // 未知 skill
        var (unknownContent, unknownErr) = catalog.ReadRef("no-such-skill", "a.md");
        Assert.Null(unknownContent);
        Assert.Contains("未知 skill", unknownErr);
    }

    [Theory]
    [InlineData("../../etc/passwd")]
    [InlineData("ref/../../../x")]
    [InlineData("../SKILL.md")]
    [InlineData("guides/../../../SKILL.md")]
    [InlineData("/etc/passwd")]
    [InlineData("C:/Windows/win.ini")]
    [InlineData("C:\\Windows\\win.ini")]
    [InlineData("\\\\server\\share\\x.md")]
    public void PathTraversal_IsRejected(string badPath)
    {
        var catalog = LoadCatalog();

        var (content, err) = catalog.ReadRef(AgentSystemPrompt.UiSplitSkillName, badPath);
        Assert.Null(content);
        Assert.False(string.IsNullOrWhiteSpace(err), $"穿越路径应被拒绝: {badPath}");

        // list 走同一道守卫
        var (entries, listErr) = catalog.ListRefs(AgentSystemPrompt.UiSplitSkillName, badPath);
        Assert.Null(entries);
        Assert.False(string.IsNullOrWhiteSpace(listErr), $"穿越路径（list）应被拒绝: {badPath}");
    }

    [Fact]
    public void TryResolveUnderRef_RejectsEscape_AndAcceptsNestedInsideRef()
    {
        var catalog = LoadCatalog();
        var refRoot = catalog.TryGet(AgentSystemPrompt.UiSplitSkillName)!.RefDirectory;

        Assert.False(AgentSkillCatalog.TryResolveUnderRef(refRoot, "../SKILL.md", out _, out _));
        Assert.False(AgentSkillCatalog.TryResolveUnderRef(refRoot, "..", out _, out _));

        // 规范写法与误带 ref/ 前缀的写法都应落回 ref/ 根下
        Assert.True(AgentSkillCatalog.TryResolveUnderRef(refRoot, "05-failure-modes.md", out var a, out _));
        Assert.True(File.Exists(a));
        Assert.True(AgentSkillCatalog.TryResolveUnderRef(refRoot, "ref/05-failure-modes.md", out var b, out _));
        Assert.Equal(a, b);
    }

    [Fact]
    public void SplitBbox_IsTightBox_NoSlackWording_InSkillAndSystemPrompt()
    {
        // 拆层框 = 完整包住真实可见边缘，可大一两像素，绝不小于元素；文案里不许暗示框可以画小或画松
        var catalog = LoadCatalog();
        var skill = catalog.TryGet(AgentSystemPrompt.UiSplitSkillName)!;
        var prompt = AgentSystemPrompt.Compose(catalog, contentDirect: true);
        foreach (var text in new[] { skill.Body, prompt })
        {
            Assert.DoesNotContain("框不必画到最外沿", text);
            Assert.DoesNotContain("框不要求精确", text);
            Assert.DoesNotContain("宁松勿紧", text);
            Assert.DoesNotContain("不多不少", text);
            Assert.DoesNotContain("不考虑任何余量", text);
            Assert.Contains("绝不能比元素小", text);
            Assert.Contains("可以比元素大一两像素", text);
        }
    }

    [Fact]
    public void ComposedSystemPrompt_IsStable_AndCarriesCatalogNotBody()
    {
        var catalog = LoadCatalog();

        var p1 = AgentSystemPrompt.Compose(catalog, contentDirect: true);
        var p2 = AgentSystemPrompt.Compose(catalog, contentDirect: true);
        Assert.Equal(p1, p2); // 逐字节稳定（前缀缓存）

        var skill = catalog.TryGet(AgentSystemPrompt.UiSplitSkillName)!;
        Assert.Contains(AgentSystemPrompt.UiSplitSkillName, p1);
        Assert.Contains("内容口径（直写）", p1);
        Assert.Contains("activate_skill(\"moss-layout-json\")", p1); // 写 ui_split_layout 前必读的 MOSS 版面 skill
        Assert.False(p1.Contains(skill.Body, StringComparison.Ordinal), "system 提示不得包含 skill 正文");
        Assert.DoesNotContain("## 五条硬约束", p1);
        Assert.DoesNotContain("四段结构", p1); // 提示词句式属 skill 细则，不进常驻
        // 但常驻底线必须在（这些是用户口定的不可下放项）
        Assert.Contains("光晕不进层", p1);
        Assert.Contains("列清单 → 查漏 → 对齐 bbox", p1);
        Assert.Contains("禁止把版面坐标当拆层框", p1);
        // MOSS 版面语法常驻底线（防偷懒不读 / 修错时往 caption 硬塞解释句或否定句）
        Assert.Contains("MOSS 版面语法硬规", p1);
        Assert.Contains("同一人物/主体全文只描述一次", p1);
        Assert.Contains("禁止解释句与数量/管理话术", p1);
        Assert.Contains("禁止防御性取景保证句", p1);
        Assert.Contains("read_skill_ref(\"moss-layout-json\", \"prompt-craft.md\")", p1);
        // 任务类型路由表：默认停点是硬规（不自动拆、不自动出图）
        Assert.Contains("任务类型路由", p1);
        Assert.Contains("默认停点", p1);
        Assert.Contains("不自动拆", p1);

        // 过审口径切换只换末段，前面一字不动（前缀缓存只失效尾部）
        var reviewed = AgentSystemPrompt.Compose(catalog, contentDirect: false);
        Assert.Contains("内容口径（过审）", reviewed);
        var directHead = p1[..p1.IndexOf("## 内容口径", StringComparison.Ordinal)];
        var reviewedHead = reviewed[..reviewed.IndexOf("## 内容口径", StringComparison.Ordinal)];
        Assert.Equal(directHead, reviewedHead);
    }

    [Fact]
    public void MossGrammarFloor_IsAlignedAcrossSystemPromptToolSchemaAndSkill()
    {
        var catalog = LoadCatalog();
        var system = AgentSystemPrompt.Compose(catalog, contentDirect: true);
        var moss = catalog.TryGet("moss-layout-json")!;
        var (craft, err) = catalog.ReadRef("moss-layout-json", "prompt-craft.md");
        Assert.Null(err);

        var layoutFn = (IDictionary<string, object>)AgentToolSchema.GetFunction("ui_split_layout")!;
        var layoutDesc = (string)layoutFn["description"];

        // 系统提示、工具描述、skill 正文与 prompt-craft 四处同口径：
        // 1) 严禁解释句/数量管理话术；2) 同一人物外观全文只写一处（含 UI 信息条头像不重复写长相）
        foreach (var text in new[] { system, layoutDesc, moss.Body, craft! })
        {
            Assert.Contains("The only character on screen", text);
            Assert.Contains("character", text);
        }
        Assert.Contains("UI / HUD 界面同口径", craft);
        Assert.Contains("MOSS 语法硬规", layoutDesc);
    }

    [Fact]
    public async Task UiDesignSkill_PinsNoMergeRule_MossSummaryStyleTip_AndSystemPromptRouting()
    {
        var catalog = LoadCatalog();
        var uiDesign = catalog.TryGet(AgentSystemPrompt.UiDesignSkillName)!;
        var moss = catalog.TryGet("moss-layout-json")!;
        var (uiSplitCraft, err) = catalog.ReadRef("moss-layout-json", "prompt-craft.md");
        Assert.Null(err);

        // 1) 置顶硬规：独立元素/按钮绝不要合并为一个物体，且位于核心原则之前
        var noMergeIdx = uiDesign.Body.IndexOf("独立的元素或按钮绝不要把多个元素合并为一个物体", StringComparison.Ordinal);
        var principlesIdx = uiDesign.Body.IndexOf("## 核心游戏 UI 设计原则", StringComparison.Ordinal);
        Assert.True(noMergeIdx > 0, "ui-design 必须明确写入「独立的元素或按钮绝不要把多个元素合并为一个物体」硬规");
        Assert.True(principlesIdx > noMergeIdx, "不合并硬规必须置顶在其余 UI 设计原则之前");
        Assert.Contains("独立的元素或按钮绝不要把多个元素合并为一个物体", uiDesign.Description);
        Assert.Contains("并排功能按钮", uiDesign.Body);
        Assert.Contains("顶部资源栏", uiDesign.Body);
        Assert.Contains("卡片组与格子栏", uiDesign.Body);
        Assert.Contains("moss-layout-json", uiDesign.Body);
        Assert.Contains("ui-split-pipeline", uiDesign.Body);

        // 2) 系统提示词路由挂载（正文不内联）
        var prompt = AgentSystemPrompt.Compose(catalog, contentDirect: true);
        Assert.Contains("activate_skill(\"ui-design\")", prompt);
        Assert.Contains("ui-design → moss-layout-json", prompt);
        Assert.False(prompt.Contains(uiDesign.Body, StringComparison.Ordinal), "system 提示不得内联 ui-design 正文");

        // 3) MOSS 核心技巧（全局风格靠 summary/style 统一托底，单个 item 保持简练）四处同口径，且双份 prompt-craft.md 逐字节一致
        var repoRoot = Directory.GetParent(UiSplitRoot())!.FullName;
        var mainMossSkillPath = Path.Combine(repoRoot, "config", "agent_skills", "moss-layout-json", "SKILL.md");
        var mainCraftPath = Path.Combine(repoRoot, "config", "agent_skills", "moss-layout-json", "ref", "prompt-craft.md");
        var uiSplitCraftPath = Path.Combine(UiSplitRoot(), "config", "agent_skills", "moss-layout-json", "ref", "prompt-craft.md");
        Assert.True(File.Exists(mainMossSkillPath), $"主仓 moss-layout-json/SKILL.md 应存在: {mainMossSkillPath}");
        Assert.True(File.Exists(mainCraftPath), $"主仓 prompt-craft.md 应存在: {mainCraftPath}");
        Assert.Equal(File.ReadAllBytes(mainCraftPath), File.ReadAllBytes(uiSplitCraftPath));

        var mainMossSkill = File.ReadAllText(mainMossSkillPath);
        foreach (var text in new[] { uiDesign.Body, moss.Body, mainMossSkill, uiSplitCraft! })
        {
            Assert.Contains("全局风格靠 `summary`（与 `style`）统一托底，不要把每个 `item` 都描写得特别复杂", text);
            Assert.Contains("4000", text);
        }

        // 4) 工具调度可激活 ui-design（普通 skill 无 ref/）
        var tools = new AgentTools(uiSplit: null, fontRoot: null, skills: catalog);
        var activated = await tools.ExecuteAsync("activate_skill", "{\"name\":\"ui-design\"}");
        Assert.Contains("\"ok\":true", activated);
        Assert.Contains("独立的元素或按钮绝不要把多个元素合并为一个物体", activated);
        var listRefs = await tools.ExecuteAsync("list_skill_refs", "{\"name\":\"ui-design\"}");
        Assert.Contains("\"ok\":false", listRefs);
    }

    [Fact]
    public void ComposedSystemPrompt_WithEmptyCatalog_StillHasResidentRules()
    {
        var prompt = AgentSystemPrompt.Compose(new AgentSkillCatalog(Array.Empty<AgentSkill>()), contentDirect: true);
        Assert.Contains("暂无可用 skill", prompt);
        Assert.Contains("坐标一律原图像素", prompt);
    }

    /// <summary>每个业务工具都要在系统提示里点名用途——漏写一个，agent 就只能去工具目录里猜（2026-11-29 从零出图三件全漏）。</summary>
    [Fact]
    public void SystemPrompt_NamesEveryBusinessTool()
    {
        var prompt = AgentSystemPrompt.Compose(new AgentSkillCatalog(Array.Empty<AgentSkill>()), contentDirect: true);
        var missing = AgentToolSchema.ToolNames
            .Where(n => n.StartsWith("ui_split_", StringComparison.Ordinal) && !prompt.Contains(n, StringComparison.Ordinal))
            .ToList();
        Assert.True(missing.Count == 0, "系统提示没提到这些工具：" + string.Join(", ", missing));
    }

    /// <summary>
    /// 概念边界与 skill 门禁回归：
    /// 1) 系统提示必须讲清「出图 / 抠图 / 切片」三者区别——已有图要抠图或切片时禁止重新生整屏图；
    /// 2) 切片 / 切图 / 抠图 / 拆层动手前强制先读 ui-split-pipeline 及 02-element-categories.md，没读禁止直接调写/生成工具；
    /// 3) 不得编造已下线或不存在的切片工具名；
    /// 4) ui-split-pipeline skill 的 description 与正文同步锚定切片触发词和「必单切 vs 不单切 / plate+icon+glyph vs control」划分。
    /// </summary>
    [Fact]
    public void SystemPrompt_DistinguishesGenerateCutoutAndSlice_AndEnforcesSkillGate()
    {
        var catalog = LoadCatalog();
        var prompt = AgentSystemPrompt.Compose(catalog, contentDirect: true);

        Assert.Contains("核心概念边界", prompt);
        Assert.Contains("出图", prompt);
        Assert.Contains("抠图", prompt);
        Assert.Contains("切片", prompt);
        Assert.Contains("禁止调 `ui_split_layout` / `ui_split_generate` 重新生整屏图", prompt);
        Assert.Contains("不是重新生图", prompt);
        Assert.Contains("不是重新生整屏图", prompt);
        // 强制门禁：切片 / 切图 / 抠图 / 拆层动手前必读 ui-split-pipeline 与 02-element-categories.md
        Assert.Contains("activate_skill(\"ui-split-pipeline\")", prompt);
        Assert.Contains("read_skill_ref(\"ui-split-pipeline\", \"02-element-categories.md\")", prompt);
        Assert.Contains("没读 skill 禁止直接调用 `ui_split_start` / `ui_split_plan` / `ui_split_extract` / `ui_split_generate`", prompt);
        // 严禁在提示词里编造已下线或不存在的工具名
        Assert.DoesNotContain("ui_split_split", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("ui_split_extract_sheet", prompt, StringComparison.Ordinal);

        // ui-split-pipeline skill 同步锚定切片触发词与单切/不单切清单
        var skill = catalog.TryGet(AgentSystemPrompt.UiSplitSkillName)!;
        foreach (var kw in new[] { "切片", "切图", "抠图", "拆层" })
            Assert.Contains(kw, skill.Description);
        Assert.Contains("什么必须单独切为元素 vs 什么不单切", skill.Body);
        Assert.Contains("背景场景与纯氛围光效", skill.Body);
        Assert.Contains("固定花纹", skill.Body);
        Assert.Contains("plate + icon + glyph", skill.Body);
        Assert.Contains("control", skill.Body);
    }

    /// <summary>全部工具常驻：tools 数组即 ToolNames 全集（读类 skill 三件 + ask_user + 拆层与出图业务工具），按名直接调用。</summary>
    [Fact]
    public void ToolsArray_ContainsEveryToolDirectly()
    {
        var built = AgentToolSchema.Build().Select(AgentToolSchema.NameOf).ToArray();
        Assert.Equal(AgentToolSchema.ToolNames, built);
        foreach (var name in new[] { "activate_skill", "list_skill_refs", "read_skill_ref", "ask_user" })
            Assert.Contains(name, built);
        // 整体提取 / 切片重绘 / 组件切分已下线（云端无图入图模型）：工具清单里不得再有它们。
        foreach (var name in new[] { "ui_split_whole_extract", "ui_split_redraw", "ui_split_split" })
            Assert.DoesNotContain(name, built);
        // 业务工具 = 从零出图四件 + 拆层十三件。
        Assert.Equal(17, built.Count(n => n.StartsWith("ui_split_", StringComparison.Ordinal)));
    }

    /// <summary>折叠层已删：query_tool_schema / call_tool 既不在 tools 数组里，也不被分发（未知名）。</summary>
    [Fact]
    public async Task FoldingLayer_IsGone()
    {
        var built = AgentToolSchema.Build().Select(AgentToolSchema.NameOf).ToArray();
        Assert.DoesNotContain("query_tool_schema", built);
        Assert.DoesNotContain("call_tool", built);
        var result = await new AgentTools().ExecuteAsync("call_tool", """{"name":"ui_split_start"}""");
        Assert.Contains("未知工具", result);
    }

    [Fact]
    public async Task ToolDispatch_ReadsSkillAndRefs()
    {
        var catalog = LoadCatalog();
        var tools = new AgentTools(uiSplit: null, fontRoot: null, skills: catalog);

        var activated = await tools.ExecuteAsync("activate_skill", "{\"name\":\"ui-split-pipeline\"}");
        Assert.Contains("\"ok\":true", activated);
        Assert.Contains("# 拆 UI 流水线", activated); // 正文只在激活时进对话

        var listed = await tools.ExecuteAsync("list_skill_refs", "{\"name\":\"ui-split-pipeline\"}");
        Assert.Contains("03-cutout-prompts.md", listed);

        var read = await tools.ExecuteAsync("read_skill_ref",
            "{\"name\":\"ui-split-pipeline\",\"path\":\"03-cutout-prompts.md\"}");
        Assert.Contains("\"ok\":true", read);
        Assert.Contains("content", read);

        var escaped = await tools.ExecuteAsync("read_skill_ref",
            "{\"name\":\"ui-split-pipeline\",\"path\":\"../../etc/passwd\"}");
        Assert.Contains("\"ok\":false", escaped);

        var unknown = await tools.ExecuteAsync("activate_skill", "{\"name\":\"nope\"}");
        Assert.Contains("未知 skill", unknown);
    }

    [Fact]
    public async Task ToolDispatch_WithoutCatalog_FailsHonestly()
    {
        var tools = new AgentTools();
        var r = await tools.ExecuteAsync("list_skill_refs", "{\"name\":\"ui-split-pipeline\"}");
        Assert.Contains("\"ok\":false", r);
        Assert.Contains("未装配", r);
    }

    [Fact]
    public void StructuredLayoutAndSemanticMove_AlignedAcrossToolSchemaAndSkills()
    {
        var catalog = LoadCatalog();
        var moss = catalog.TryGet("moss-layout-json")!;
        var (spec, specErr) = catalog.ReadRef("moss-layout-json", "layout-spec.md");
        Assert.Null(specErr);
        var split = catalog.TryGet(AgentSystemPrompt.UiSplitSkillName)!;

        // 1) ui_split_layout schema：layout 与 ops 互斥（均非 required），ops 声明 move + BoxTransform 字段
        var layoutFn = (IDictionary<string, object>)AgentToolSchema.GetFunction("ui_split_layout")!;
        var layoutParams = (IDictionary<string, object>)layoutFn["parameters"];
        var layoutRequired = (IList<string>)layoutParams["required"];
        Assert.DoesNotContain("layout", layoutRequired);
        Assert.DoesNotContain("ops", layoutRequired);
        var layoutJson = System.Text.Json.JsonSerializer.Serialize(layoutFn);
        Assert.Contains("\"ops\"", layoutJson);
        Assert.Contains("\"relativeTo\"", layoutJson);
        Assert.Contains("\"clamp\"", layoutJson);

        // 2) ui_split_plan schema：update[].move 声明 BoxTransform 字段与语义移动指引
        var planFn = (IDictionary<string, object>)AgentToolSchema.GetFunction("ui_split_plan")!;
        var planDesc = (string)planFn["description"];
        Assert.Contains("update[].move", planDesc);
        var planJson = System.Text.Json.JsonSerializer.Serialize(planFn);
        Assert.Contains("\"move\"", planJson);
        Assert.Contains("\"relativeTo\"", planJson);

        // 3) Skill 文档同步：moss-layout-json 与 ref/layout-spec.md 含 rect 与 ops.move；ui-split-pipeline 含 update[].move
        Assert.Contains("rect", moss.Body);
        Assert.Contains("ops.move", moss.Body);
        Assert.Contains("rect", spec);
        Assert.Contains("ops.move", spec);
        Assert.Contains("ui_split_plan update[].move", split.Body);
    }

    [Fact]
    public void StudioApp_SkillCatalog_ResolvesFromSameRootAsProvidersConfig()
    {
        // 只在仓库内跑（测试 bin 向上能找到 ui-split/）；根解析必须与 providers.json 同一入口。
        var root = UiSplitRoot();
        Assert.True(Directory.Exists(Path.Combine(root, "config", "agent_skills")),
            $"应为 <ui-split>/config/agent_skills，实际 root={root}");
        Assert.Equal(Path.Combine(root, "config", "agent_skills"), AgentSkillCatalog.GetSkillsRoot(root));
    }
}
