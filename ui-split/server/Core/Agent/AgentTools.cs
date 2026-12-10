using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SpritePipeline.Core.Logging;
using SpritePipeline.Core.UiSplit;

namespace SpritePipeline.Core.Agent;

/// <summary>
/// Agent 工具执行（ui-split 裁剪版核心壳）：ExecuteAsync 分发 + 参数校验 + skill 三件读类 + ask_user + meta 两件
/// + 看图内联通道（看图工具把 data URI 排队，ReAct 循环在工具组闭合后追加为多模态消息）。
/// ui_split_* 工具实现在 AgentTools.UiSplit.cs（screen 身份，无项目解析；actor 恒 agent:builtin）。
/// 没有图床：ui-split 不装配临时图床，看图一律内联 data URI（本地/云端视觉模型都按声明内联）。
/// </summary>
public sealed partial class AgentTools
{
    /// <summary>后端装配缺失类报错的统一后缀（agent 改参数无法修复，只能如实告知用户）。</summary>
    const string DeployIssue = "（后端部署问题，与参数无关；停止重试，如实告诉用户）";

    static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    readonly UiSplitService? _uiSplit;
    /// <summary>用户上传字体的查找根（&lt;root&gt;/assets/fonts/）；null = ui_split_fonts 只给系统字体。</summary>
    readonly string? _fontRoot;
    /// <summary>Skill 目录（&lt;root&gt;/config/agent_skills 扫描结果；null/空 = skill 三件工具明确报未装配）。</summary>
    readonly AgentSkillCatalog? _skills;

    /// <summary>会话当前界面游标（宿主按会话绑定注入；工具入参 screenId 缺省时用它）。</summary>
    public string? ScreenId { get; set; }
    /// <summary>当前 runId（宿主注入，日志归属用）。</summary>
    public string? RunId { get; set; }
    /// <summary>宿主注入：新建界面并把本会话改挂过去（界面名 → 新 screenId）。null = 宿主没装配，工具明确报错。</summary>
    public Func<string, string>? CreateScreen { get; set; }

    /// <summary>附图内联模式（恒 true：ui-split 无图床，看图一律 data URI）。保留属性位对齐老结构。</summary>
    public bool InlineNodeMedia { get; set; } = true;
    readonly List<object> _pendingMedia = new();

    public AgentTools(UiSplitService? uiSplit = null, string? fontRoot = null, AgentSkillCatalog? skills = null)
    {
        _uiSplit = uiSplit;
        _fontRoot = fontRoot;
        _skills = skills;
    }

    public async Task<string> ExecuteAsync(string name, string argumentsJson, CancellationToken ct = default)
    {
        JsonElement args;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
            args = doc.RootElement.Clone();
        }
        catch (Exception ex)
        {
            return Err($"工具参数不是合法 JSON: {ex.Message}");
        }

        try
        {
            // 所有工具直接由模型调用：先按同一份 schema 返回可行动的字段级错误，
            // 避免 RequireStr 抛出只有「缺少参数」的泛化异常。
            if (AgentToolSchema.GetFunction(name) is { } fn
                && ValidateArgs(fn, args) is { } violation)
                return InputErr(name, fn, violation);

            return await DispatchCoreAsync(name, args, ct);
        }
        catch (Exception ex)
        {
            PipeLog.Error("AgentTools", $"工具执行失败 name={name}: {ex.Message}", ex);
            // 业务校验错误（InvalidOperationException / ArgumentException）原文直给；其它类型是程序内部异常，
            // 换参数重试没有意义，明说出来，免得 agent 反复试。
            if (ex is InvalidOperationException or ArgumentException)
                return Err(ex.Message);
            return Err($"工具内部错误（{ex.GetType().Name}: {ex.Message}）。这不是参数问题：不要换参数反复重试，如实告诉用户。");
        }
    }

    /// <summary>按名分发到各工具实现。</summary>
    async Task<string> DispatchCoreAsync(string name, JsonElement args, CancellationToken ct)
    {
        var result = name switch
        {
            "activate_skill" => ActivateSkill(args),
            "list_skill_refs" => ListSkillRefs(args),
            "read_skill_ref" => ReadSkillRef(args),
            "ask_user" => AskUser(args),
            "ui_split_new_screen" => UiSplitNewScreen(args),
            "ui_split_canvas_size" => UiSplitCanvasSize(args),
            "ui_split_layout" => UiSplitLayout(args),
            "ui_split_generate" => UiSplitGenerate(args),
            "ui_split_start" => UiSplitStart(args),
            "ui_split_status" => UiSplitStatus(args),
            "ui_split_task_status" => UiSplitTaskStatus(args),
            "ui_split_plan" => UiSplitPlan(args),
            "ui_split_view" => await UiSplitViewAsync(args, ct),
            "ui_split_extract" => UiSplitExtract(args),
            "ui_split_edit" => UiSplitEdit(args),
            "ui_split_apply" => UiSplitApply(args),
            "ui_split_abandon" => UiSplitAbandon(args),
            "ui_split_discard" => UiSplitDiscard(args),
            "ui_split_fonts" => UiSplitFonts(args),
            "ui_split_text" => UiSplitText(args),
            "ui_split_finish" => UiSplitFinish(args),
            _ => Err($"未知工具: {name}。可用工具见 tools 列表"),
        };
        // 未声明参数禁止无声丢弃：工具实现按 schema 白名单取参，多传的字段会被直接丢掉——
        // 这里捞出来随返回留痕（ignored/warning），否则调用方拿到 ok:true 会误以为写进去了。
        if (AgentToolSchema.GetFunction(name) is { } fn
            && UnknownArgNames(fn, args) is { } unknown && unknown.Count > 0)
            result = WithUnknownArgsWarning(result, name, unknown);
        // 每次工具调用落一条字段级摘要（只记字段名/长度，不记内容与凭证）：agent 行为可观测。
        PipeLog.Info("AgentTools", $"tool_call {name}{SummarizeToolArgs(args)} [run={RunId ?? "-"}]");
        return result;
    }

    /// <summary>
    /// 批量交互追问只做校验与规范化，不读写业务状态。ReActRunner 识别成功结果后硬停本轮，
    /// 前端把持久化的 Ask 渲染到独立提问区。
    /// </summary>
    static string AskUser(JsonElement args)
    {
        var proposalBasis = Str(args, "proposalBasis")?.Trim();
        if (string.IsNullOrWhiteSpace(proposalBasis))
            return Err("ask_user 缺少非空 proposalBasis；必须先写明当前已确认的锚点与待决边界，再检查问题是否仍在其范围内");

        if (!args.TryGetProperty("questions", out var questionsEl) || questionsEl.ValueKind != JsonValueKind.Array)
            return Err("ask_user 的 questions 必须是数组，且至少包含 1 个问题");

        var questions = new List<AgentAskQuestion>();
        var questionIndex = 0;
        foreach (var questionEl in questionsEl.EnumerateArray())
        {
            questionIndex++;
            if (questionEl.ValueKind != JsonValueKind.Object)
                return Err($"ask_user 的第 {questionIndex} 个 question 必须是对象");
            var question = Str(questionEl, "question")?.Trim();
            if (string.IsNullOrWhiteSpace(question))
                return Err($"ask_user 的第 {questionIndex} 个问题缺少非空 question");
            if (!questionEl.TryGetProperty("options", out var optionsEl) || optionsEl.ValueKind != JsonValueKind.Array)
                return Err($"ask_user 的第 {questionIndex} 个问题 options 必须是数组，且包含 2～4 个选项");

            var options = new List<AgentAskOption>();
            foreach (var item in optionsEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    return Err($"ask_user 的第 {questionIndex} 个问题中每个 option 必须是对象");
                var label = Str(item, "label")?.Trim();
                if (string.IsNullOrWhiteSpace(label))
                    return Err($"ask_user 的第 {questionIndex} 个问题中每个 option 都必须有非空 label");
                var proposalFit = Str(item, "proposalFit")?.Trim();
                if (string.IsNullOrWhiteSpace(proposalFit))
                    return Err($"ask_user 的第 {questionIndex} 个问题中每个 option 都必须有非空 proposalFit，逐项说明它怎样符合当前锚点");
                var description = Str(item, "description")?.Trim() is { Length: > 0 } d ? d : null;
                options.Add(new AgentAskOption
                {
                    Label = label!,
                    Description = description,
                });
            }
            if (options.Count is < 2 or > 4)
                return Err($"ask_user 的第 {questionIndex} 个问题必须提供 2～4 个选项");
            if (options.Select(o => o.Label).Distinct(StringComparer.Ordinal).Count() != options.Count)
                return Err($"ask_user 的第 {questionIndex} 个问题中选项 label 不能重复");

            questions.Add(new AgentAskQuestion { Question = question!, Options = options });
        }
        if (questions.Count == 0)
            return Err("ask_user 的 questions 必须至少包含 1 个问题");

        return Ok(new { ok = true, questions });
    }

    // —— skill 读取（目录由宿主按 &lt;root&gt;/config/agent_skills 装配） ——

    /// <summary>
    /// 读 SKILL.md 正文。正文不进系统提示（目录只常驻 name+description）——工艺细则全走这里现读，
    /// 所以历史被截断/换了会话后要重读；系列 skill 会提示先读 ref 对应细则再动手。
    /// </summary>
    string ActivateSkill(JsonElement args)
    {
        if (_skills == null || _skills.Count == 0)
            return Err("Skill 目录未装配或为空" + DeployIssue);
        var name = RequireStr(args, "name");
        var skill = _skills.TryGet(name);
        if (skill == null)
        {
            var known = string.Join(", ", _skills.Skills.Select(s => s.Name));
            PipeLog.Warn("AgentTools", $"activate_skill 被拒 name={name} reason=未知skill [{LogWho}]");
            return Err($"未知 skill: {name}。可用 skill: {(string.IsNullOrEmpty(known) ? "（无）" : known)}");
        }
        PipeLog.Info("AgentTools", $"activate_skill name={skill.Name} [{LogWho}]");
        return Ok(new
        {
            ok = true,
            name = skill.Name,
            description = skill.Description,
            body = skill.Body,
            hasRef = skill.HasRefTree,
            hint = skill.HasRefTree
                ? "这是系列 skill：SKILL.md 仅为路由，细则在 ref/。动手前必须 read_skill_ref 读这一步对应的细则（目录先 list_skill_refs）；只读 SKILL.md 就开做 = 不合格。"
                : null,
        });
    }

    string ListSkillRefs(JsonElement args)
    {
        if (_skills == null || _skills.Count == 0)
            return Err("Skill 目录未装配或为空" + DeployIssue);
        var name = RequireStr(args, "name");
        var path = Str(args, "path");
        var (entries, err) = _skills.ListRefs(name, path);
        if (err != null) return Err(err);
        PipeLog.Info("AgentTools", $"list_skill_refs name={name} path={path ?? ""} count={entries!.Count}");
        return Ok(new
        {
            ok = true,
            name,
            path = path ?? "",
            entries = entries.Select(e => new { e.Path, e.Name, e.Kind }).ToList(),
        });
    }

    string ReadSkillRef(JsonElement args)
    {
        if (_skills == null || _skills.Count == 0)
            return Err("Skill 目录未装配或为空" + DeployIssue);
        var name = RequireStr(args, "name");
        var path = RequireStr(args, "path");
        var (content, err) = _skills.ReadRef(name, path);
        if (err != null) return Err(err);
        PipeLog.Info("AgentTools", $"read_skill_ref name={name} path={path} len={content!.Length}");
        return Ok(new
        {
            ok = true,
            name,
            path,
            content,
        });
    }

    string LogWho => $"run={RunId ?? "-"}";

    /// <summary>结构化校验/未知工具错误：{ok:false, tool, message, field?, expected?, actual?, hint?}。</summary>
    static string MetaErr(string tool, string message, string? field = null, string? expected = null, string? actual = null,
        string? hint = null)
    {
        var body = new Dictionary<string, object?>
        {
            ["ok"] = false,
            ["tool"] = tool,
            ["message"] = message,
        };
        if (field != null) body["field"] = field;
        if (expected != null) body["expected"] = expected;
        if (actual != null) body["actual"] = actual;
        if (hint != null) body["hint"] = hint;
        return JsonSerializer.Serialize(body, JsonOpts);
    }

    /// <summary>
    /// 将 schema 校验失败转成可立即修正的反馈。字段名和类型不足以让 Agent 知道目标 id 从何而来；
    /// 因而一并给出字段语义。schema 是唯一真相，避免维护第二份参数表。
    /// </summary>
    static string InputErr(string tool, object fnSchema, (string field, string expected, string actual) violation)
    {
        var detail = PropertyDescription(fnSchema, violation.field);
        var fieldText = string.IsNullOrWhiteSpace(detail) ? violation.field : $"{violation.field}（{detail}）";
        var message = $"{tool} 参数无效：{fieldText} 期望 {violation.expected}，实际 {violation.actual}。";
        var hint = (tool, violation.field) switch
        {
            (_, "jobId") => "先 ui_split_start 开工拿 jobId（或 ui_split_status 不带 jobId 列出本界面已有作业），把 jobId 带进本次调用再重试。",
            (_, "screenId") => "会话没有绑定界面：把 screenId 显式带进本次调用再重试（界面 id 形如 scr_xxxx，用户消息或上下文里应有）。",
            _ => $"请在本次调用参数中补齐或修正 {violation.field} 后重试。",
        };
        return MetaErr(tool, message, violation.field, violation.expected, violation.actual, hint);
    }

    static string? PropertyDescription(object fnSchema, string field)
    {
        if (fnSchema is not IDictionary<string, object> fn
            || !fn.TryGetValue("parameters", out var parametersObj)
            || parametersObj is not IDictionary<string, object> parameters
            || !parameters.TryGetValue("properties", out var propsObj)
            || propsObj is not IDictionary<string, object> props
            || !props.TryGetValue(field, out var propertyObj)
            || propertyObj is not IDictionary<string, object> property
            || !property.TryGetValue("description", out var description))
            return null;
        return description as string;
    }

    /// <summary>按当前 schema 做基本校验：必填字段存在、顶层字段类型匹配。null 值跳过类型检查（patch 语义允许 null=删除）。</summary>
    internal static (string field, string expected, string actual)? ValidateArgs(object fnSchema, JsonElement args)
    {
        var fn = (IDictionary<string, object>)fnSchema;
        var parameters = (IDictionary<string, object>)fn["parameters"];

        if (args.ValueKind != JsonValueKind.Object)
            return ("(root)", "object", KindName(args.ValueKind));

        if (parameters.TryGetValue("required", out var reqObj) && reqObj is List<string> required)
        {
            foreach (var r in required)
            {
                if (!args.TryGetProperty(r, out var v) || v.ValueKind == JsonValueKind.Null)
                    return (r, "必填字段", "缺失");
                if (v.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(v.GetString()))
                    return (r, "非空 string", "空字符串");
            }
        }

        if (parameters.TryGetValue("properties", out var propsObj) && propsObj is IDictionary<string, object> props)
        {
            foreach (var p in args.EnumerateObject())
            {
                if (p.Value.ValueKind == JsonValueKind.Null) continue;
                if (!props.TryGetValue(p.Name, out var schemaObj) || schemaObj is not IDictionary<string, object> ps)
                    continue; // schema 未声明的字段（开放 object）不拦
                if (!ps.TryGetValue("type", out var tObj) || tObj is not string t)
                    continue;
                if (!TypeMatches(t, p.Value.ValueKind))
                    return (p.Name, t, KindName(p.Value.ValueKind));
            }
        }
        return null;
    }

    static bool TypeMatches(string schemaType, JsonValueKind kind) => schemaType switch
    {
        "string" => kind == JsonValueKind.String,
        "number" or "integer" => kind == JsonValueKind.Number,
        "boolean" => kind is JsonValueKind.True or JsonValueKind.False,
        "array" => kind == JsonValueKind.Array,
        "object" => kind == JsonValueKind.Object,
        _ => true,
    };

    static string KindName(JsonValueKind kind) => kind switch
    {
        JsonValueKind.String => "string",
        JsonValueKind.Number => "number",
        JsonValueKind.True or JsonValueKind.False => "boolean",
        JsonValueKind.Array => "array",
        JsonValueKind.Object => "object",
        JsonValueKind.Null => "null",
        _ => kind.ToString(),
    };

    /// <summary>收集 args 里 schema 未声明的顶层字段名（实现按白名单取参，未声明字段会被丢——必须让调用方看见）。</summary>
    static List<string>? UnknownArgNames(object fnSchema, JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object
            || fnSchema is not IDictionary<string, object> fn
            || !fn.TryGetValue("parameters", out var parametersObj)
            || parametersObj is not IDictionary<string, object> parameters
            || !parameters.TryGetValue("properties", out var propsObj)
            || propsObj is not IDictionary<string, object> properties)
            return null;
        List<string>? unknown = null;
        foreach (var a in args.EnumerateObject())
        {
            if (!properties.ContainsKey(a.Name))
                (unknown ??= new List<string>()).Add(a.Name);
        }
        return unknown;
    }

    /// <summary>把未声明参数警告附加到工具结果：原字段全保留 + ignored([...]) + warning 一句话。非对象/坏 JSON 原样返回。</summary>
    static string WithUnknownArgsWarning(string resultJson, string toolName, List<string> unknown)
    {
        try
        {
            using var doc = JsonDocument.Parse(resultJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return resultJson;
            var body = new Dictionary<string, object?>();
            foreach (var p in doc.RootElement.EnumerateObject())
                body[p.Name] = p.Value.Clone();
            body["ignored"] = unknown;
            body["warning"] = $"{toolName} 收到未声明参数、已忽略未生效: {string.Join(", ", unknown)}；请核对该工具的参数表";
            return JsonSerializer.Serialize(body, JsonOpts);
        }
        catch (JsonException)
        {
            return resultJson;
        }
    }

    /// <summary>工具结果是否业务失败（{ok:false,...}）；失败时拆出 error 文本。</summary>
    // —— 看图内联通道（无图床：一律 data URI） ——

    /// <summary>看图类工具回执里的送达说明（单一出处）。图紧跟在本组工具结果之后送到（同一轮内）。</summary>
    internal string ImageDeliveryNote =>
        "画面会紧跟在本组工具结果之后送到你眼前（同一轮内，不需要结束回合、不需要等用户）；直接继续，看到图再下结论。";

    /// <summary>
    /// 把一张要给模型看的图排进待送队列（内联 data URI）。由 ReAct 循环在工具组闭合后统一取走、
    /// 拼成多模态消息——不看是哪个工具排的，所有看图工具走同一出口。
    /// </summary>
    void QueueImageForModel(byte[] png)
    {
        _pendingMedia.Add(new Dictionary<string, object>
        {
            ["type"] = "image_url",
            ["image_url"] = new Dictionary<string, object> { ["url"] = ImageDataUri(png) },
        });
    }

    /// <summary>取走待送给模型的附图 parts（image_url 元素）；取后清空。</summary>
    public object[] DrainPendingMedia()
    {
        if (_pendingMedia.Count == 0) return Array.Empty<object>();
        var parts = _pendingMedia.ToArray();
        _pendingMedia.Clear();
        return parts;
    }

    /// <summary>字节 → data:image/…;base64,… URI（本地 LLM 附图：llama.cpp 只认 data URI，不拉远程 URL）。</summary>
    internal static string ImageDataUri(byte[] bytes)
    {
        var (mime, _) = SniffImage(bytes);
        return $"data:{mime};base64,{Convert.ToBase64String(bytes)}";
    }

    /// <summary>
    /// 拆 data:&lt;mime&gt;;base64,&lt;data&gt; 为 (mime, base64)。
    /// data URI 的格式只在这里定义一次。非 data URI、缺 base64 段或空载荷返回 null。
    /// </summary>
    internal static (string Mime, string Base64)? ParseImageDataUri(string dataUrl)
    {
        const string marker = ";base64,";
        if (!dataUrl.StartsWith("data:", StringComparison.Ordinal)) return null;
        var at = dataUrl.IndexOf(marker, StringComparison.Ordinal);
        if (at < 0) return null;
        var base64 = dataUrl[(at + marker.Length)..];
        if (base64.Length == 0) return null;
        var mime = dataUrl[5..at];
        return (mime.Length == 0 ? "image/png" : mime, base64);
    }

    static string? Str(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    internal static string RequireStr(JsonElement el, string name)
    {
        var s = Str(el, name);
        if (string.IsNullOrWhiteSpace(s))
            throw new InvalidOperationException($"缺少参数: {name}");
        return s!;
    }

    internal static double? Num(JsonElement el, string name)
    {
        if (!el.TryGetProperty(name, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d)) return d;
        if (v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), out var d2)) return d2;
        return null;
    }

    static string Ok(object body) => JsonSerializer.Serialize(body, JsonOpts);

    static string Err(string error, int status = 400)
        => JsonSerializer.Serialize(new { ok = false, error, status }, JsonOpts);

    static (string mime, string ext) SniffImage(byte[] bytes)
    {
        if (bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
            return ("image/png", "png");
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            return ("image/jpeg", "jpg");
        if (bytes.Length >= 12 && bytes[0] == 'R' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == 'F'
            && bytes[8] == 'W' && bytes[9] == 'E' && bytes[10] == 'B' && bytes[11] == 'P')
            return ("image/webp", "webp");
        return ("image/png", "png");
    }

    /// <summary>工具调用的字段级摘要（只记字段名/长度，不记内容与凭证），供 pipe log 检测字段误用。</summary>
    static string SummarizeToolArgs(JsonElement args)
    {
        var s = "";
        foreach (var key in new[] { "screenId", "jobId", "mode", "elementId" })
            if (args.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String)
                s += $" {key}={v.GetString()}";
        if (args.TryGetProperty("elements", out var els) && els.ValueKind == JsonValueKind.Array)
            s += $" elements={els.GetArrayLength()}";
        return s;
    }
}
