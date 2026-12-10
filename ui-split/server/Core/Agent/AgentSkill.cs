using System;

namespace SpritePipeline.Core.Agent;

/// <summary>
/// 一条 Agent Skill。
/// 普通 skill：仅 SKILL.md。
/// 系列 skill（可选）：同目录下挂 ref/ 树（子文件夹+子文档），SKILL.md 作路由，细则按需 list/read。
/// </summary>
public sealed class AgentSkill
{
    public string Name { get; init; } = "";
    public string Description { get; init; } = "";
    /// <summary>SKILL.md 去掉 frontmatter 后的正文。</summary>
    public string Body { get; init; } = "";
    /// <summary>SKILL.md 绝对路径。</summary>
    public string SourcePath { get; init; } = "";
    /// <summary>该 skill 根目录（含 SKILL.md；系列 skill 另有可选 ref/）。</summary>
    public string RootDirectory { get; init; } = "";

    public string RefDirectory
        => string.IsNullOrEmpty(RootDirectory) ? "" : System.IO.Path.Combine(RootDirectory, "ref");

    /// <summary>是否为系列 skill（存在 ref/ 目录）。</summary>
    public bool HasRefTree
        => !string.IsNullOrEmpty(RefDirectory) && System.IO.Directory.Exists(RefDirectory);
}

/// <summary>list_skill_refs 的一条。</summary>
public sealed class SkillRefEntry
{
    /// <summary>相对 ref/ 的路径，用 / 分隔。</summary>
    public string Path { get; init; } = "";
    public string Name { get; init; } = "";
    /// <summary>dir | file</summary>
    public string Kind { get; init; } = "";
}
