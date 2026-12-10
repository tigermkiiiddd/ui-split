using System;
using System.Collections.Generic;
using System.Linq;
using SpritePipeline.Core.Config;

namespace SpritePipeline.Core.Providers;

/// <summary>
/// 统一的 Provider/Model 解析器。消除 HTTP 生成路由、Agent 生成委托、MCP 生成入口
/// 三处的模型解析重复代码。按 §2 直接改干净，不留旧路径。
/// </summary>
public static class ProviderModelResolver
{
    /// <summary>
    /// HTTP 生成路由口径：必须显式指定 providerId + modelId，返回详细错误（含合法候选）。
    /// </summary>
    public static (Provider? provider, ProviderModel? model, string? err) ResolveRequired(
        this ProviderConfigBundle cfg, string? providerId, string? modelId, string requiredType)
    {
        if (string.IsNullOrEmpty(providerId))
            return (null, null, $"providerId required。合法候选: {ProviderCandidates(cfg)}");
        var provider = cfg.Providers.FirstOrDefault(p => p.ProviderId == providerId);
        if (provider == null)
            return (null, null, $"未知 providerId: '{providerId}'。合法候选: {ProviderCandidates(cfg)}");
        if (string.IsNullOrEmpty(modelId))
            return (null, null, $"modelId required。Provider '{provider.ProviderId}' 下的合法候选: {ModelCandidates(provider)}");
        var model = provider.Models.FirstOrDefault(m => m.Id == modelId);
        if (model == null)
            return (null, null, $"Provider '{provider.ProviderId}' 下不存在模型 '{modelId}'。合法候选: {ModelCandidates(provider)}");
        if (model.Type != requiredType)
            return (null, null, $"模型 '{model.Id}' 的类型是 {model.Type}，本接口需要 type={requiredType} 的模型");
        return (provider, model, null);
    }

    /// <summary>
    /// 文本模型解析的**唯一入口**（Agent / 提示词辅助 / 压缩全走这里，2026-09-28 定稿）：
    /// - 显式带 providerId/modelId → 按显式值解析；未知 / 类型不符 = 报错，不换模型；
    /// - 未带 → 用「默认文本模型」：**内存覆盖层优先**（<see cref="UserPrefsOverlay"/>，设置页选的），
    ///   没设过则回落基线（config/user_prefs.json 的 defaults.text，即 bundle.Defaults）；
    /// - 没有默认、或默认已失效 → 报错指路，**绝不改挑列表里第一个**。
    /// 无 default、无 fallback：用户选了什么就跑什么；前端不得自带「取第一个文本模型」之类的替身规则
    /// （反例见 AGENTS.md §18——两套规则并存时，用户改了配置也不生效）。
    /// </summary>
    public static (Provider? provider, ProviderModel? model, string? err) ResolveConfiguredText(
        this ProviderConfigBundle cfg, string? providerId, string? modelId)
    {
        if (!string.IsNullOrWhiteSpace(providerId))
        {
            var p = cfg.Providers.FirstOrDefault(x => x.ProviderId == providerId);
            if (p == null) return (null, null, $"未知 providerId: '{providerId}'。合法候选: {ProviderCandidates(cfg)}");
            if (!string.IsNullOrWhiteSpace(modelId))
            {
                var m = p.Models.FirstOrDefault(x => x.Id == modelId);
                if (m == null) return (null, null, $"Provider '{providerId}' 下不存在模型 '{modelId}'。合法候选: {ModelCandidates(p)}");
                if (m.Type != "text") return (null, null, $"模型 '{m.Id}' 类型是 {m.Type}，需要 type=text");
                return (p, m, null);
            }
            var only = p.Models.FirstOrDefault(x => x.Type == "text");
            if (only == null) return (null, null, $"Provider '{providerId}' 下没有 type=text 的模型");
            return (p, only, null);
        }
        if (!string.IsNullOrWhiteSpace(modelId))
        {
            foreach (var p in cfg.Providers)
            {
                var m = p.Models.FirstOrDefault(x => x.Id == modelId);
                if (m == null) continue;
                if (m.Type != "text") return (null, null, $"模型 '{m.Id}' 类型是 {m.Type}，需要 type=text");
                return (p, m, null);
            }
            return (null, null, $"未知 modelId: '{modelId}'。合法候选: {TextModelCandidates(cfg)}");
        }
        // 默认来源：内存覆盖层（设置页的选择）> 基线（user_prefs.json）。两处都不是 providers.json。
        var dft = UserPrefsOverlay.Get()?.Text ?? cfg.Defaults?.Text;
        if (string.IsNullOrWhiteSpace(dft?.ProviderId) || string.IsNullOrWhiteSpace(dft.ModelId))
            return (null, null, "未配置默认文本模型：请在设置页选择「默认文本模型」后重试");
        var dp = cfg.Providers.FirstOrDefault(x => x.ProviderId == dft.ProviderId);
        if (dp == null)
            return (null, null, $"默认文本模型指向未知 provider '{dft.ProviderId}'，请在设置页重选（合法候选: {ProviderCandidates(cfg)}）");
        var dm = dp.Models.FirstOrDefault(x => x.Id == dft.ModelId);
        if (dm == null)
            return (null, null, $"默认文本模型 '{dft.ModelId}' 在 provider '{dft.ProviderId}' 下已不存在，请在设置页重选（该 provider 合法候选: {ModelCandidates(dp)}）");
        if (dm.Type != "text")
            return (null, null, $"默认文本模型 '{dm.Id}' 类型是 {dm.Type}，需要 type=text，请在设置页重选");
        return (dp, dm, null);
    }

    /// <summary>
    /// 生成类模型（image）解析的**唯一入口**（AGENTS.md §18）：
    /// - 显式带 modelId（可用 providerId 限定范围）→ 按显式值解析；未知 / 类型不符 = 报错，不换模型；
    /// - 未带 modelId → 只认**声明了本任务角色**（capabilities.tasks 含 role）且类型匹配的模型：恰好一个才返回；
    ///   0 个或多个都报错，指路去 providers.json 或界面显式选。
    /// 禁止「取列表里第一个」兜底：同一张图换个模型语义就变（如 MOSS 读版面 JSON，Qwen-Image 不读）。
    /// </summary>
    public static (Provider? provider, ProviderModel? model, string? err) ResolveForRole(
        this ProviderConfigBundle cfg, string? providerId, string? modelId, string role, string requiredType, string purpose)
    {
        if (!string.IsNullOrEmpty(providerId) && !cfg.Providers.Any(p => p.ProviderId == providerId))
            return (null, null, $"未知 providerId: '{providerId}'。合法候选: {ProviderCandidates(cfg)}");
        var pairs = cfg.Providers
            .Where(p => string.IsNullOrEmpty(providerId) || p.ProviderId == providerId)
            .SelectMany(p => p.Models.Select(m => (p, m)))
            .ToList();
        if (!string.IsNullOrEmpty(modelId))
        {
            var hits = pairs.Where(h => h.m.Id == modelId).ToList();
            if (hits.Count == 0)
                return (null, null, string.IsNullOrEmpty(providerId)
                    ? $"未知 modelId: '{modelId}'"
                    : $"Provider '{providerId}' 下不存在模型 '{modelId}'");
            if (hits.Count > 1)
                return (null, null, $"模型 id '{modelId}' 在多个 provider 下存在（{string.Join(", ", hits.Select(h => h.p.ProviderId))}），请同时指定 providerId");
            var (hp, hm) = hits[0];
            if (hm.Type != requiredType) return (null, null, $"模型 '{hm.Id}' 类型是 {hm.Type}，需要 type={requiredType}");
            return (hp, hm, null);
        }
        var declared = pairs.Where(h => h.m.Type == requiredType && h.m.Capabilities.Tasks.Contains(role)).ToList();
        if (declared.Count == 1) return (declared[0].p, declared[0].m, null);
        if (declared.Count == 0)
            return (null, null, $"没有声明{purpose}（{role}）的 {requiredType} 模型：请在 providers.json 把 \"{role}\" 加到对应模型的 capabilities.tasks 上，或在界面显式选择模型");
        return (null, null, $"任务 '{role}' 被多个 {requiredType} 模型声明（{string.Join(", ", declared.Select(h => $"{h.p.ProviderId}/{h.m.Id}"))}），只允许保留一个（providers.json 的 capabilities.tasks）");
    }

    /// <summary>
    /// 音频模型默认口径：type=audio 且支持指定 action（tts/music）。
    /// </summary>
    public static (Provider? provider, ProviderModel? model, string? err) ResolveDefaultAudio(
        this ProviderConfigBundle cfg, string? providerId, string? modelId, string action)
    {
        bool Ok(ProviderModel m) =>
            m.Type == "audio" && (action == "tts" ? m.Capabilities.Tts : m.Capabilities.Music);
        if (!string.IsNullOrEmpty(providerId))
        {
            var p = cfg.Providers.FirstOrDefault(x => x.ProviderId == providerId);
            if (p == null) return (null, null, $"未知 providerId: '{providerId}'");
            var m = !string.IsNullOrEmpty(modelId)
                ? p.Models.FirstOrDefault(x => x.Id == modelId)
                : p.Models.FirstOrDefault(Ok);
            if (m == null)
                return (null, null, string.IsNullOrEmpty(modelId)
                    ? $"Provider '{providerId}' 下没有支持 {action} 的 audio 模型"
                    : $"Provider '{providerId}' 下不存在模型 '{modelId}'");
            if (m.Type != "audio") return (null, null, $"模型 '{m.Id}' 类型是 {m.Type}，需要 audio");
            if (!Ok(m))
                return (null, null, action == "tts"
                    ? $"模型 '{m.Id}' 不支持 TTS"
                    : $"模型 '{m.Id}' 不支持音乐生成");
            return (p, m, null);
        }
        if (!string.IsNullOrEmpty(modelId))
        {
            foreach (var p in cfg.Providers)
            {
                var m = p.Models.FirstOrDefault(x => x.Id == modelId);
                if (m == null) continue;
                if (m.Type != "audio") return (null, null, $"模型 '{m.Id}' 类型是 {m.Type}，需要 audio");
                if (!Ok(m))
                    return (null, null, action == "tts"
                        ? $"模型 '{m.Id}' 不支持 TTS"
                        : $"模型 '{m.Id}' 不支持音乐生成");
                return (p, m, null);
            }
            return (null, null, $"未知 modelId: '{modelId}'");
        }
        foreach (var p in cfg.Providers)
        {
            var m = p.Models.FirstOrDefault(Ok);
            if (m != null) return (p, m, null);
        }
        return (null, null, $"配置中没有 type=audio 且支持 {action} 的模型");
    }

    /// <summary>
    /// 任务角色解析的**唯一入口**（契约 docs/specs/2026-11-11-model-task-resolution.md）：
    /// 扫描全部模型的 capabilities.tasks，恰好一个声明该角色才返回；0 个或多于 1 个都报错，
    /// 无兜底、无按 id 字面量猜测。路由按角色找模型，不再硬编码模型 id。
    /// </summary>
    public static (Provider? provider, ProviderModel? model, string? err) ResolveForTask(
        this ProviderConfigBundle cfg, string task)
    {
        var hits = cfg.Providers
            .SelectMany(p => p.Models.Where(m => m.Capabilities.Tasks.Contains(task)).Select(m => (p, m)))
            .ToList();
        if (hits.Count == 1) return (hits[0].p, hits[0].m, null);
        if (hits.Count == 0)
            return (null, null, $"任务 '{task}' 未在任何模型上声明（providers.json 的 capabilities.tasks）");
        return (null, null, $"任务 '{task}' 被多个模型声明，只允许保留一个（providers.json 的 capabilities.tasks）：{string.Join(", ", hits.Select(h => $"{h.p.ProviderId}/{h.m.Id}"))}");
    }

    /// <summary>
    /// 任务角色解析结果的前端视图（GET /api/providers 的 resolvedRoles，AGENTS.md §18：前端不自己挑模型）。
    /// 对配置里声明过的每个任务角色，按 <see cref="ResolveForTask"/> 同一规则解析；
    /// 解析不出（0 个 / 多个）的角色不进表。
    /// </summary>
    public static Dictionary<string, (string ProviderId, string ModelId)> ResolvedRolesOf(this ProviderConfigBundle cfg)
    {
        var map = new Dictionary<string, (string ProviderId, string ModelId)>(StringComparer.Ordinal);
        var roles = cfg.Providers.SelectMany(p => p.Models).SelectMany(m => m.Capabilities.Tasks).Distinct(StringComparer.Ordinal);
        foreach (var role in roles)
        {
            var (p, m, err) = cfg.ResolveForTask(role);
            if (err == null && p != null && m != null) map[role] = (p.ProviderId, m.Id);
        }
        return map;
    }

    static string ProviderCandidates(ProviderConfigBundle cfg)
        => string.Join(", ", cfg.Providers.Select(p => p.ProviderId));

    static string ModelCandidates(Provider provider)
        => string.Join(", ", provider.Models.Select(m => m.Id));

    static string TextModelCandidates(ProviderConfigBundle cfg)
    {
        var ids = cfg.Providers.SelectMany(p => p.Models).Where(m => m.Type == "text").Select(m => m.Id).ToList();
        return ids.Count > 0 ? string.Join(", ", ids) : "（无 type=text 模型）";
    }
}
