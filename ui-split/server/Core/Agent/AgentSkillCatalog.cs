using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using SpritePipeline.Core.Logging;

namespace SpritePipeline.Core.Agent;

/// <summary>
/// 扫描 &lt;root&gt;/config/agent_skills/*/SKILL.md。
/// ui-split 版：无专家分域（主 agent 一个视野，不分 Full/主路由/专家三档）——
/// 只剩一套目录：name+description 常驻 system 提示，正文经 activate_skill 现读，ref/ 细则经 list/read_skill_ref 按需读。
/// 磁盘目录不缓存主文：系统提示构建、激活和 ref 读取均使用当前文件，历史 LLM 日志不改写。
/// </summary>
public sealed class AgentSkillCatalog
{
    public const string RefFolderName = "ref";

    readonly Dictionary<string, AgentSkill> _byName;
    readonly string? _skillsRoot;

    AgentSkillCatalog(string skillsRoot) : this(Array.Empty<AgentSkill>())
    {
        _skillsRoot = skillsRoot;
    }

    public AgentSkillCatalog(IEnumerable<AgentSkill> skills)
    {
        _byName = new Dictionary<string, AgentSkill>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in skills ?? Array.Empty<AgentSkill>())
        {
            if (string.IsNullOrWhiteSpace(s.Name)) continue;
            _byName[s.Name.Trim()] = s;
        }
    }

    public IReadOnlyList<AgentSkill> Skills
        => (_skillsRoot == null ? _byName.Values.AsEnumerable() : ReadDirectory(_skillsRoot))
            .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();

    public int Count => _skillsRoot == null ? _byName.Count : Skills.Count;

    public AgentSkill? TryGet(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        return Skills.FirstOrDefault(s => string.Equals(s.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 拼进 system 提示的 skill 目录：只有 name + description 常驻；
    /// 正文不进提示（activate_skill 现读），系列 skill 的 ref/ 细则按需 list/read。
    /// </summary>
    public string BuildSystemPromptSection()
    {
        var sb = new StringBuilder();
        var skills = Skills;
        sb.Append("【Skills 目录】仅 name 与 description（常驻）。");
        sb.Append("普通 skill：activate_skill(name) 读 SKILL.md。");
        sb.Append("系列 skill（目录旁标注 [系列]）：SKILL.md 只是路由，细则在 ref/ 下，用 list_skill_refs / read_skill_ref 按需读，不要一次摊开。目录：");
        if (skills.Count == 0)
        {
            sb.Append("（暂无可用 skill，按本提示的常驻底线执行）");
            return sb.ToString();
        }
        foreach (var s in skills)
        {
            sb.Append(" · ");
            sb.Append(s.Name);
            if (s.HasRefTree) sb.Append("[系列]");
            sb.Append(" — ");
            sb.Append(string.IsNullOrWhiteSpace(s.Description) ? "（无描述）" : s.Description.Trim());
        }
        return sb.ToString();
    }

    /// <summary>列出系列 skill 的 ref/ 子项。非系列 skill 返回 error。</summary>
    public (IReadOnlyList<SkillRefEntry>? entries, string? error) ListRefs(string skillName, string? relativePath = null)
    {
        var (skill, absDir, err) = ResolveRefDirectory(skillName, relativePath);
        if (err != null) return (null, err);
        var refRoot = skill!.RefDirectory;
        var entries = new List<SkillRefEntry>();
        foreach (var d in Directory.EnumerateDirectories(absDir!).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileName(d);
            entries.Add(new SkillRefEntry
            {
                Name = name,
                Kind = "dir",
                Path = ToRefRelative(refRoot, d),
            });
        }
        foreach (var f in Directory.EnumerateFiles(absDir!).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileName(f);
            if (name.StartsWith(".", StringComparison.Ordinal)) continue;
            entries.Add(new SkillRefEntry
            {
                Name = name,
                Kind = "file",
                Path = ToRefRelative(refRoot, f),
            });
        }
        return (entries, null);
    }

    /// <summary>读取系列 skill 的 ref/ 下单个文本文件。</summary>
    public (string? content, string? error) ReadRef(string skillName, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            return (null, "read_skill_ref 需要 path（相对该 skill 的 ref/）");
        var skill = TryGet(skillName);
        if (skill == null) return (null, $"未知 skill: {skillName}");
        if (!skill.HasRefTree)
            return (null, $"「{skill.Name}」不是系列 skill（无 ref/）。普通 skill 用 activate_skill 即可。");

        if (!TryResolveUnderRef(skill.RefDirectory, relativePath, out var abs, out var err))
            return (null, err);
        if (Directory.Exists(abs))
            return (null, $"path 是目录，请用 list_skill_refs：{ToRefRelative(skill.RefDirectory, abs)}");
        if (!File.Exists(abs))
            return (null, $"文件不存在: {relativePath}。path 相对 ref/ 根、不带 ref/ 前缀（如 02-element-categories.md）；不确定路径先 list_skill_refs");

        var ext = Path.GetExtension(abs);
        if (!IsAllowedRefFile(ext))
            return (null, $"不支持的 ref 类型: {ext}（允许 .md .txt .json .yaml .yml .csv）");

        try { return (File.ReadAllText(abs, Encoding.UTF8), null); }
        catch (Exception ex) { return (null, $"读取失败: {ex.Message}"); }
    }

    static bool IsAllowedRefFile(string ext)
    {
        ext = (ext ?? "").ToLowerInvariant();
        return ext is ".md" or ".txt" or ".json" or ".yaml" or ".yml" or ".csv" or ".tsv";
    }

    (AgentSkill? skill, string? absDir, string? error) ResolveRefDirectory(string skillName, string? relativePath)
    {
        var skill = TryGet(skillName);
        if (skill == null) return (null, null, $"未知 skill: {skillName}");
        if (!skill.HasRefTree)
            return (null, null, $"「{skill.Name}」不是系列 skill（无 ref/）。普通 skill 用 activate_skill 即可。");
        if (string.IsNullOrWhiteSpace(relativePath))
            return (skill, skill.RefDirectory, null);
        if (!TryResolveUnderRef(skill.RefDirectory, relativePath, out var abs, out var err))
            return (null, null, err);
        if (File.Exists(abs))
            return (null, null, $"path 是文件，请用 read_skill_ref：{ToRefRelative(skill.RefDirectory, abs)}");
        if (!Directory.Exists(abs))
            return (null, null, $"目录不存在: {relativePath}。path 相对 ref/ 根且不带 ref/ 前缀，缺省=根目录；先不带 path 调 list_skill_refs 可看全目录");
        return (skill, abs, null);
    }

    /// <summary>把用户相对路径解析到 refRoot 下，防 .. 穿越（安全关键，勿放宽）。</summary>
    internal static bool TryResolveUnderRef(string refRoot, string relativePath, out string absolutePath, out string? error)
    {
        absolutePath = "";
        error = null;
        if (string.IsNullOrWhiteSpace(refRoot) || !Directory.Exists(refRoot))
        {
            error = "ref 根不存在";
            return false;
        }
        var norm = (relativePath ?? "").Replace('\\', '/').Trim();
        while (norm.StartsWith("./", StringComparison.Ordinal)) norm = norm[2..];
        // 模型常按文档口径把 ref 根写成 "ref/xx"（path 本就相对 ref/）——归一化掉这个前缀，避免无谓 400
        while (norm.StartsWith("ref/", StringComparison.OrdinalIgnoreCase)) norm = norm[4..];
        if (norm.StartsWith("/") || norm.Contains(':', StringComparison.Ordinal))
        {
            error = "path 必须相对 ref/，禁止绝对路径";
            return false;
        }
        var parts = norm.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Any(p => p == ".."))
        {
            error = "path 禁止包含 ..";
            return false;
        }
        parts = parts.Where(p => p != ".").ToArray();
        var candidate = Path.GetFullPath(Path.Combine(new[] { refRoot }.Concat(parts).ToArray()));
        var rootFull = Path.GetFullPath(refRoot);
        var rootPrefix = rootFull.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!candidate.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(candidate, rootFull, StringComparison.OrdinalIgnoreCase))
        {
            error = "path 越出 ref/ 目录";
            return false;
        }
        absolutePath = candidate;
        return true;
    }

    static string ToRefRelative(string refRoot, string absolutePath)
    {
        var rootFull = Path.GetFullPath(refRoot);
        var absFull = Path.GetFullPath(absolutePath);
        if (string.Equals(rootFull, absFull, StringComparison.OrdinalIgnoreCase)) return "";
        return Path.GetRelativePath(rootFull, absFull).Replace('\\', '/');
    }

    /// <summary>从 &lt;root&gt;/config/agent_skills 加载；目录不存在则空目录。</summary>
    public static AgentSkillCatalog LoadFromRoot(string root)
    {
        if (string.IsNullOrWhiteSpace(root))
            return new AgentSkillCatalog(Array.Empty<AgentSkill>());
        return LoadFromDirectory(GetSkillsRoot(root));
    }

    public static string GetSkillsRoot(string root)
        => Path.Combine(root, "config", "agent_skills");

    public static AgentSkillCatalog LoadFromDirectory(string skillsRoot)
    {
        if (string.IsNullOrWhiteSpace(skillsRoot))
            return new AgentSkillCatalog(Array.Empty<AgentSkill>());
        var catalog = new AgentSkillCatalog(Path.GetFullPath(skillsRoot));
        PipeLog.Info("AgentSkill", $"已装配实时技能目录 count={catalog.Count} from {skillsRoot}");
        return catalog;
    }

    static IReadOnlyList<AgentSkill> ReadDirectory(string skillsRoot)
    {
        var list = new List<AgentSkill>();
        if (string.IsNullOrWhiteSpace(skillsRoot) || !Directory.Exists(skillsRoot))
        {
            PipeLog.Info("AgentSkill", $"skills 目录不存在或未配置: {skillsRoot ?? "-"}");
            return list;
        }

        foreach (var dir in Directory.EnumerateDirectories(skillsRoot))
        {
            var path = Path.Combine(dir, "SKILL.md");
            if (!File.Exists(path)) continue;
            try
            {
                var raw = File.ReadAllText(path, Encoding.UTF8);
                var skill = ParseSkillMarkdown(raw, path);
                if (skill == null)
                {
                    PipeLog.Warn("AgentSkill", $"跳过无 name 的 skill: {path}");
                    continue;
                }
                // 目录名与 frontmatter name 不一致时以 frontmatter 为准，记一条 info
                var folder = Path.GetFileName(dir);
                if (!string.Equals(folder, skill.Name, StringComparison.OrdinalIgnoreCase))
                    PipeLog.Info("AgentSkill", $"skill 目录名={folder} frontmatter name={skill.Name} path={path}");
                list.Add(skill);
            }
            catch (Exception ex)
            {
                PipeLog.Warn("AgentSkill", $"加载失败 {path}: {ex.Message}");
            }
        }

        return list;
    }

    /// <summary>解析 Cursor 风格 SKILL.md（YAML frontmatter name/description + 正文）。</summary>
    internal static AgentSkill? ParseSkillMarkdown(string raw, string sourcePath = "")
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var text = raw.Replace("\r\n", "\n");
        string? name = null;
        string? description = null;
        string body;

        if (text.StartsWith("---", StringComparison.Ordinal))
        {
            var end = text.IndexOf("\n---", 3, StringComparison.Ordinal);
            if (end < 0) return null;
            var fm = text.Substring(3, end - 3).Trim('\n');
            body = text[(end + 4)..].TrimStart('\n');
            name = ReadFrontmatterField(fm, "name");
            description = ReadFrontmatterField(fm, "description");
        }
        else
        {
            body = text.Trim();
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            // 无 frontmatter 时用文件父目录名
            if (!string.IsNullOrEmpty(sourcePath))
                name = Path.GetFileName(Path.GetDirectoryName(sourcePath));
        }
        if (string.IsNullOrWhiteSpace(name)) return null;

        var rootDir = "";
        if (!string.IsNullOrEmpty(sourcePath))
        {
            var parent = Path.GetDirectoryName(sourcePath);
            if (!string.IsNullOrEmpty(parent))
                rootDir = Path.GetFullPath(parent);
        }

        return new AgentSkill
        {
            Name = name.Trim(),
            Description = (description ?? "").Trim(),
            Body = body.Trim(),
            SourcePath = sourcePath,
            RootDirectory = rootDir,
        };
    }

    /// <summary>
    /// 读简单 YAML 标量：支持 name: x、description: &gt;- 多行缩进块（拼成一行）。
    /// </summary>
    static string? ReadFrontmatterField(string frontmatter, string key)
    {
        var lines = frontmatter.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var m = Regex.Match(line, @"^" + Regex.Escape(key) + @"\s*:\s*(.*)$");
            if (!m.Success) continue;
            var rest = m.Groups[1].Value.Trim();
            if (rest is ">" or "|-" or "|" or ">-")
            {
                var sb = new StringBuilder();
                for (var j = i + 1; j < lines.Length; j++)
                {
                    var L = lines[j];
                    if (L.Length == 0) { sb.Append(' '); continue; }
                    if (L[0] is ' ' or '\t')
                    {
                        if (sb.Length > 0) sb.Append(' ');
                        sb.Append(L.Trim());
                    }
                    else break;
                }
                return sb.ToString().Trim();
            }
            // 去掉成对引号
            if (rest.Length >= 2 && ((rest[0] == '"' && rest[^1] == '"') || (rest[0] == '\'' && rest[^1] == '\'')))
                rest = rest[1..^1];
            return rest;
        }
        return null;
    }
}
