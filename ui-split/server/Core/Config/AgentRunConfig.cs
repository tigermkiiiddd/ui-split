using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using SpritePipeline.Core.Logging;

namespace SpritePipeline.Core.Config;

/// <summary>
/// Agent 运行编排配置（单源 = &lt;ui-split 根&gt;/config/agent.json）。
/// ui-split 无子代理与会话长跑：管主 agent 的步数上限 / 回帖截断 / 内容口径开关。
/// 文件缺失或字段缺失一律走默认值——配置文件是可选的运营旋钮，不是启动前提。
/// 会话 TTL 清理不做（单进程、会话短，随库共存）；maxConcurrent 单会话互斥由 run 表判（一会话一 run）。
/// </summary>
public sealed class AgentRunConfig
{
    /// <summary>单个 run 的 ReAct 步数上限（默认 40；ui-split 会话短，够用）。</summary>
    public int MaxSteps { get; set; } = 40;

    /// <summary>最终答复超出此长度截断（字符），防长回帖撑爆前端（0=不限）。</summary>
    public int ReplyCharLimit { get; set; } = 20000;

    /// <summary>
    /// 内容口径开关（老仓库同款，设置页勾选热生效）：true=直写模式（默认）；false=过审模式。
    /// 影响下一轮 run 的系统提示词内容口径段。
    /// </summary>
    public bool ContentDirect { get; set; } = true;

    /// <summary>拆 UI 看图各模式出图的长边上限（超过分页）。</summary>
    public int ViewMaxEdge { get; set; } = 2048;

    /// <summary>配置文件绝对路径（LoadFromFile 装配）：设置页开关落盘用；null=内存态（测试/未落盘场景）。</summary>
    public string? ConfigPath { get; set; }

    static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true,
    };

    /// <summary>读改写共用的解析选项：agent.json 是人当界面用的配置文件（带 // 注释、允许尾逗号）。</summary>
    static readonly JsonDocumentOptions LooseJson = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>从 &lt;root&gt;/config/agent.json 加载；文件缺失/坏则全默认（不炸启动）。</summary>
    public static AgentRunConfig LoadFromRoot(string root)
    {
        if (string.IsNullOrWhiteSpace(root))
            return Normalize(new AgentRunConfig());
        return LoadFromFile(Path.Combine(root, "config", "agent.json"));
    }

    public static AgentRunConfig LoadFromFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            PipeLog.Info("AgentRunConfig", $"agent.json 不存在，编排配置走默认值: {path ?? "-"}");
            return Normalize(new AgentRunConfig());
        }
        try
        {
            var cfg = JsonSerializer.Deserialize<AgentRunConfig>(File.ReadAllText(path), JsonOpts) ?? new AgentRunConfig();
            Normalize(cfg);
            cfg.ConfigPath = Path.GetFullPath(path);
            PipeLog.Info("AgentRunConfig",
                $"已加载 agent.json maxSteps={cfg.MaxSteps} replyCharLimit={cfg.ReplyCharLimit} contentDirect={cfg.ContentDirect} viewMaxEdge={cfg.ViewMaxEdge} from {path}");
            return cfg;
        }
        catch (Exception ex)
        {
            PipeLog.Error("AgentRunConfig", $"agent.json 加载失败 {path}: {ex.Message}，编排配置走默认值", ex);
            return Normalize(new AgentRunConfig());
        }
    }

    static AgentRunConfig Normalize(AgentRunConfig cfg)
    {
        if (cfg.MaxSteps < 1) cfg.MaxSteps = 40;
        if (cfg.ReplyCharLimit < 0) cfg.ReplyCharLimit = 20000;
        if (cfg.ViewMaxEdge < 256) cfg.ViewMaxEdge = 256;
        if (cfg.ViewMaxEdge > 8192) cfg.ViewMaxEdge = 8192;
        return cfg;
    }

    /// <summary>
    /// 落盘内容口径开关并更新内存态（设置页勾选热生效的唯一入口）。读改写 agent.json：
    /// 只动 contentDirect 一个键，文件里其它键（含不认识的扩展键）原样保留。
    /// 文件不存在则新建最小文件。坏 JSON 不落盘、不改内存（§12b：坏值不生效），返回 false 由调用方报错。
    /// </summary>
    public bool SetContentDirect(bool contentDirect)
    {
        if (string.IsNullOrWhiteSpace(ConfigPath))
        {
            ContentDirect = contentDirect;
            return true;
        }
        try
        {
            JsonNode root;
            if (File.Exists(ConfigPath))
            {
                var existing = JsonNode.Parse(File.ReadAllText(ConfigPath), documentOptions: LooseJson);
                if (existing is not JsonObject obj)
                {
                    PipeLog.Error("AgentRunConfig", $"agent.json 不是 JSON 对象，开关落盘作废: {ConfigPath}");
                    return false;
                }
                root = obj;
            }
            else
            {
                root = new JsonObject();
            }
            root["contentDirect"] = contentDirect;
            File.WriteAllText(ConfigPath, root.ToJsonString(JsonOpts));
            ContentDirect = contentDirect;
            PipeLog.Info("AgentRunConfig", $"内容口径开关已切换并落盘 contentDirect={contentDirect} path={ConfigPath}");
            return true;
        }
        catch (Exception ex)
        {
            PipeLog.Error("AgentRunConfig", $"agent.json 开关落盘失败 {ConfigPath}: {ex.Message}，本次切换作废", ex);
            return false;
        }
    }
}
