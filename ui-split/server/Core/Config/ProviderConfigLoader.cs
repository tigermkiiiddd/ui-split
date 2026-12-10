using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using SpritePipeline.Core.Providers;

namespace SpritePipeline.Core.Config;

/// <summary>
/// 读 config/providers.json(非秘密 Provider 定义,三层:provider → models[] → capabilities) + .env(纯 key) → 合成运行时对象。
/// </summary>
public static class ProviderConfigLoader
{
    static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    /// <summary>
    /// 读 providers.json 文档（只有模型配置；用户偏好见 UserPrefsStore）。
    ///
    /// 本地覆盖：同目录若存在 <c>providers.local.json</c>，整份替换仓库版（本地优先，不做逐字段合并）。
    /// 用途=开发者的私人 provider 配置（本机代理地址、私有会话标识、个人使用痕迹）只留本机，
    /// 由 .gitignore 挡住不进仓库/不进镜像；仓库版则是对外发布的干净配置。
    /// 两份文件格式相同；存在即用，坏文件按解析失败报错（不静默回退，§12b 坏文件绝不生效）。
    /// </summary>
    public static ProvidersDoc LoadDoc(string configPath)
    {
        var localPath = Path.Combine(
            Path.GetDirectoryName(configPath) ?? "", LocalOverrideFileName);
        var effectivePath = File.Exists(localPath) ? localPath : configPath;

        if (!File.Exists(effectivePath))
            throw new FileNotFoundException($"Provider 配置不存在: {effectivePath}");
        var json = File.ReadAllText(effectivePath);
        return JsonSerializer.Deserialize<ProvidersDoc>(json, JsonOpts)
            ?? throw new InvalidDataException($"providers 配置解析失败: {effectivePath}");
    }

    /// <summary>本地覆盖文件名（与 providers.json 同目录）。由 ui-split/.gitignore 挡住。</summary>
    public const string LocalOverrideFileName = "providers.local.json";

    /// <summary>
    /// 把 PUT /api/admin/providers 的保存报文解析成 Provider 列表(只为跑免鉴权纠偏这类
    /// 需要 adapter 知识的判据)。**落盘不走这条路径**——Provider POCO 认不全文件里的扩展字段,
    /// 拿它序列化回去就是丢字段(SaveProviders(string) 直接吃原始报文就是为了这个)。
    /// 报文没有 providers 数组返回 null。
    /// </summary>
    public static List<Provider>? ParseProvidersBody(string bodyJson)
        => (JsonSerializer.Deserialize<ProvidersDoc>(bodyJson, JsonOpts))?.Providers;

    /// <summary>读 providers.json。返回 Provider 列表。</summary>
    public static List<Provider> LoadProviders(string configPath) => LoadDoc(configPath).Providers;

    /// <summary>读 .env 文件 → 字典。失败返回空字典(.env 不存在视为没有 key)。</summary>
    public static Dictionary<string, string> LoadEnv(string envPath)
    {
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!File.Exists(envPath)) return dict;
        foreach (var line in File.ReadAllLines(envPath))
        {
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#')) continue;
            var eq = line.IndexOf('=');
            if (eq < 0) continue;
            var k = line[..eq].Trim();
            var v = line[(eq + 1)..].Trim().Trim('"');
            dict[k] = v;
        }
        return dict;
    }

    /// <summary>按 Provider.keyEnvVar 从 env 取 key。找不到返回 null。</summary>
    public static ProviderSecret? ResolveSecret(Provider provider, IReadOnlyDictionary<string, string> env)
    {
        if (string.IsNullOrEmpty(provider.KeyEnvVar)) return null;
        return env.TryGetValue(provider.KeyEnvVar, out var key) && !string.IsNullOrEmpty(key)
            ? new ProviderSecret(provider.ProviderId, key)
            : null;
    }

    /// <summary>
    /// 写 providers.json(全量保存口,PUT /api/admin/providers 的唯一落盘点)。非秘密配置(base URL/model/capabilities)。
    /// providers[] 数组是权威的——新增/删除/排序由报文决定;但文件里已存在的 provider/model,
    /// **报文里没出现的键保留原值**,报文里显式写 null 才算清空。
    /// 这条规矩挡的是"回传整份 = 把不认识的字段冲掉":设置页的读模型只含它认识的那几个字段
    /// (extraHeaders 这类 provider 级字段不在其中),少了这条,每保存一次就把手改配置抹一层。
    /// 覆盖前留单份 .bak(手改配置被冲时可回滚);tmp + File.Move 原子替换,写一半不留半个文件。
    /// </summary>
    public static void SaveProviders(string configPath, string bodyJson)
    {
        var body = JsonNode.Parse(bodyJson) as JsonObject
            ?? throw new InvalidDataException("providers 保存报文不是 JSON 对象");
        if (body["providers"] is not JsonArray providers)
            throw new InvalidDataException("providers 保存报文缺少 providers 数组");

        var previousDoc = ReadObjectOrNull(configPath);
        var previousProviders = previousDoc?["providers"] as JsonArray;
        // 顶层非 providers 键（如 splitChannel）同样保留：设置页的全量保存报文只带 providers[]，
        // 少了这条，每保存一次就把手改的部署通道字段抹掉（与 capabilities 保留同一口径）。
        KeepAbsentKeys(body, previousDoc, "providers");

        foreach (var pnode in providers)
        {
            if (pnode is not JsonObject provider) continue;
            var previous = FindBy(previousProviders, "providerId", TextOf(provider["providerId"]));
            KeepAbsentKeys(provider, previous, "models");

            if (provider["models"] is not JsonArray models) continue;
            var previousModels = previous?["models"] as JsonArray;
            foreach (var mnode in models)
            {
                if (mnode is not JsonObject model) continue;
                var previousModel = FindBy(previousModels, "id", TextOf(model["id"]));
                KeepAbsentKeys(model, previousModel, "capabilities");
                // capabilities 同理:GET 按 type 只回该类型有意义的字段,别的类型下的旧值
                // 报文里不会出现,不能被一次保存顺手清掉。
                if (model["capabilities"] is JsonObject caps)
                    KeepAbsentKeys(caps, previousModel?["capabilities"] as JsonObject);
            }
        }

        WriteRaw(configPath, body.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>
    /// 读旧文件用于"保留报文没带的键"。空文件/坏 JSON 一律当"没有旧文件"——
    /// 保存口同时也是坏配置的修复通道,不能因为旧文件读不动就把保存也堵死。
    /// </summary>
    static JsonObject? ReadObjectOrNull(string path)
    {
        if (!File.Exists(path)) return null;
        var text = File.ReadAllText(path);
        if (string.IsNullOrWhiteSpace(text)) return null;
        try { return JsonNode.Parse(text) as JsonObject; }
        catch (JsonException) { return null; }
    }

    /// <summary>把 previous 里 target 没出现的键补回 target(浅层;容器键由调用方另行处理)。</summary>
    static void KeepAbsentKeys(JsonObject target, JsonObject? previous, params string[] skip)
    {
        if (previous == null) return;
        foreach (var (key, value) in previous)
        {
            if (target.ContainsKey(key) || Array.IndexOf(skip, key) >= 0) continue;
            target[key] = value?.DeepClone();
        }
    }

    /// <summary>把保存报文里指定 provider 的 keyEnvVar 置空(免鉴权适配器纠偏的落盘体现);报文没带该 provider 就跳过。
    /// 纠偏规则本身在 ProviderRegistry(adapter 知识),这里只把结论落到报文上,不重写第二份判据。</summary>
    public static string WithEmptyKeyEnvVars(string bodyJson, IReadOnlyCollection<string> providerIds)
    {
        if (providerIds.Count == 0) return bodyJson;
        if (JsonNode.Parse(bodyJson) is not JsonObject body || body["providers"] is not JsonArray providers)
            return bodyJson;
        foreach (var pnode in providers)
        {
            if (pnode is not JsonObject provider) continue;
            if (!providerIds.Contains(TextOf(provider["providerId"]) ?? "")) continue;
            provider["keyEnvVar"] = "";
        }
        return body.ToJsonString();
    }

    /// <summary>覆盖前留单份 .bak(手改配置被冲时可回滚);tmp + File.Move 原子替换,写一半不留半个文件。</summary>
    static void WriteRaw(string configPath, string json)
    {
        if (File.Exists(configPath))
            File.Copy(configPath, configPath + ".bak", overwrite: true);
        var tmpPath = configPath + ".tmp";
        File.WriteAllText(tmpPath, json);
        File.Move(tmpPath, configPath, overwrite: true);
    }

    /// <summary>provider 级可直接补的字段(identity 键 providerId 与容器键 models 单列，见 PatchProviders)。</summary>
    static readonly string[] ProviderPatchFields = { "displayName", "baseUrl", "slbBaseUrl", "keyEnvVar", "proxy", "extraHeaders" };
    /// <summary>model 级可直接补的字段(identity 键 id 与容器键 capabilities 单列)。</summary>
    static readonly string[] ModelPatchFields = { "displayName", "type", "adapter" };
    /// <summary>ModelCapabilities 已声明的键(camelCase)。不在表里的键按 [JsonExtensionData] 原样写入并回报，不静默吞。</summary>
    static readonly Lazy<HashSet<string>> KnownCapabilityKeys = new(() => new HashSet<string>(
        typeof(ModelCapabilities).GetProperties()
            .Where(p => p.Name != nameof(ModelCapabilities.ExtraFields))
            .Select(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name)),
        StringComparer.Ordinal));

    /// <summary>
    /// 按补丁局部改 providers.json:只覆盖补丁里出现的字段,其余字节级保留(含本类不认识的扩展字段)。
    /// 与 SaveProviders 的分工:SaveProviders=整份覆盖(全量编辑器保存);PatchProviders=定点改
    /// —— 改一个 capability 不必回传整份文件,也就没有「回传不全 = 把别的字段冲掉」这种风险。
    /// 定位:providers[] 按 providerId、models[] 按 id,找不到即失败(不静默新增半个 provider);
    /// capabilities 按键合并(只覆盖传到的键)。
    /// 未知字段直接报错(拼错字段名不会被静默忽略);无实际变化不落盘,不白造一份 .bak。
    /// 用户偏好（默认模型）不在这里，见 UserPrefsStore。
    /// </summary>
    public static ProviderPatchResult PatchProviders(string configPath, string patchJson)
    {
        var result = new ProviderPatchResult();
        if (!File.Exists(configPath))
        {
            result.Error = $"Provider 配置不存在: {configPath}";
            return result;
        }

        JsonObject doc;
        JsonObject patch;
        try
        {
            doc = JsonNode.Parse(File.ReadAllText(configPath)) as JsonObject
                ?? throw new InvalidDataException("根节点不是对象");
            patch = JsonNode.Parse(patchJson) as JsonObject
                ?? throw new InvalidDataException("补丁根节点不是对象");
        }
        catch (Exception ex)
        {
            result.Error = $"解析失败: {ex.Message}";
            return result;
        }

        foreach (var key in patch.Select(kv => kv.Key))
        {
            // PATCH 只定点改 providers；顶层只放行这一个键（其余仍报错，不写半个文件）。
            if (key is not "providers")
            {
                result.Error = $"补丁顶层只支持 providers（收到 '{key}'；用户偏好请走 PUT /api/user-prefs）";
                return result;
            }
        }

        if (doc["providers"] is not JsonArray providers)
        {
            result.Error = "providers.json 缺少 providers 数组";
            return result;
        }

        if (patch.ContainsKey("providers"))
        {
            if (patch["providers"] is not JsonArray patchProviders)
            {
                result.Error = "补丁 providers 必须是数组";
                return result;
            }
            foreach (var pnode in patchProviders)
            {
                if (pnode is not JsonObject pp)
                {
                    result.Error = "补丁 providers[] 的元素必须是对象";
                    return result;
                }
                var providerId = TextOf(pp["providerId"]);
                if (string.IsNullOrEmpty(providerId))
                {
                    result.Error = "补丁 providers[] 缺少 providerId";
                    return result;
                }
                if (FindBy(providers, "providerId", providerId) is not JsonObject provider)
                {
                    result.Error = $"未知 providerId: '{providerId}'。合法候选: {JoinIds(providers, "providerId")}";
                    return result;
                }
                var providerPath = $"providers[{providerId}]";
                foreach (var key in pp.Select(kv => kv.Key))
                {
                    if (key is "providerId" or "models") continue;
                    if (!ProviderPatchFields.Contains(key))
                    {
                        result.Error = $"{providerPath} 不支持字段 '{key}'（可补: providerId/models/{string.Join("/", ProviderPatchFields)}）";
                        return result;
                    }
                }
                foreach (var field in ProviderPatchFields)
                {
                    if (!ApplyScalar(provider, pp, field, providerPath, result)) return result;
                }

                if (pp.ContainsKey("models"))
                {
                    if (pp["models"] is not JsonArray patchModels)
                    {
                        result.Error = $"{providerPath}.models 必须是数组";
                        return result;
                    }
                    if (provider["models"] is not JsonArray models)
                    {
                        result.Error = $"{providerPath} 在配置里没有 models 数组，无法按 id 定位";
                        return result;
                    }
                    foreach (var mnode in patchModels)
                    {
                        if (mnode is not JsonObject pm)
                        {
                            result.Error = $"{providerPath}.models[] 的元素必须是对象";
                            return result;
                        }
                        var modelId = TextOf(pm["id"]);
                        if (string.IsNullOrEmpty(modelId))
                        {
                            result.Error = $"{providerPath}.models[] 缺少 id";
                            return result;
                        }
                        if (FindBy(models, "id", modelId) is not JsonObject model)
                        {
                            result.Error = $"{providerPath} 下未知 model id: '{modelId}'。合法候选: {JoinIds(models, "id")}";
                            return result;
                        }
                        var modelPath = $"{providerPath}.models[{modelId}]";
                        foreach (var key in pm.Select(kv => kv.Key))
                        {
                            if (key is "id" or "capabilities") continue;
                            if (!ModelPatchFields.Contains(key))
                            {
                                result.Error = $"{modelPath} 不支持字段 '{key}'（可补: id/capabilities/{string.Join("/", ModelPatchFields)}）";
                                return result;
                            }
                        }
                        foreach (var field in ModelPatchFields)
                        {
                            if (!ApplyScalar(model, pm, field, modelPath, result)) return result;
                        }

                        if (pm.ContainsKey("capabilities"))
                        {
                            if (pm["capabilities"] is not JsonObject patchCaps)
                            {
                                result.Error = $"{modelPath}.capabilities 必须是对象";
                                return result;
                            }
                            if (model["capabilities"] is not JsonObject caps)
                            {
                                caps = new JsonObject();
                                model["capabilities"] = caps;
                            }
                            foreach (var (capKey, capValue) in patchCaps.ToList())
                            {
                                var path = $"{modelPath}.capabilities.{capKey}";
                                if (!KnownCapabilityKeys.Value.Contains(capKey))
                                {
                                    // 拼错的字段名若当扩展字段写入，会静默无效又污染配置——先按拼写相似度拦一道。
                                    var near = NearestKnownCapabilityKey(capKey);
                                    if (near != null)
                                    {
                                        result.Error = $"{path} 不是已声明能力字段（是否想写 '{near}'？）。"
                                                     + "确属自定义扩展字段请改走 PUT 全量保存，或在 ModelCapabilities 里声明该字段。";
                                        return result;
                                    }
                                    result.UnknownCapabilityKeys.Add(path);
                                }
                                var before = caps[capKey]?.ToJsonString() ?? "null";
                                var after = capValue?.ToJsonString() ?? "null";
                                caps[capKey] = capValue?.DeepClone();
                                if (before != after) result.Changed.Add($"{path}: {before} -> {after}");
                            }
                        }
                    }
                }
            }
        }

        // 没有实际变化就不落盘:不白造一份与现文件同内容的 .bak。
        if (result.Changed.Count == 0)
        {
            result.Ok = true;
            return result;
        }
        WriteRaw(configPath, doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        result.Ok = true;
        return result;
    }

    /// <summary>把补丁里的标量字段写进目标对象(补丁没这个键就跳过);值必须是字符串或 null。变化记入 result。</summary>
    static bool ApplyScalar(JsonObject target, JsonObject patch, string key, string path, ProviderPatchResult result)
    {
        if (!patch.ContainsKey(key)) return true;
        var value = patch[key];
        if (value is not null && value is not JsonValue)
        {
            result.Error = $"{path}.{key} 必须是字符串或 null";
            return false;
        }
        var before = target[key]?.ToJsonString() ?? "null";
        var after = value?.ToJsonString() ?? "null";
        if (value is null) target.Remove(key);
        else target[key] = value.DeepClone();
        if (before != after) result.Changed.Add($"{path}.{key}: {before} -> {after}");
        return true;
    }

    static string? TextOf(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>
    /// 在已声明能力键里找与输入最接近的一个（编辑距离 ≤2 或大小写仅差）；找不到返回 null。
    /// 用于把"拼错的字段名"和"真正的自定义扩展字段"区分开——前者会静默无效，必须报错。
    /// </summary>
    static string? NearestKnownCapabilityKey(string key)
    {
        string? best = null;
        var bestDist = int.MaxValue;
        foreach (var known in KnownCapabilityKeys.Value)
        {
            if (string.Equals(known, key, StringComparison.OrdinalIgnoreCase)) return known;
            var d = EditDistance(key, known);
            if (d < bestDist) { bestDist = d; best = known; }
        }
        return bestDist <= 2 ? best : null;
    }

    /// <summary>Levenshtein 距离（两串都很短，O(nm) 足够）。</summary>
    static int EditDistance(string a, string b)
    {
        var prev = new int[b.Length + 1];
        var cur = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) prev[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = char.ToLowerInvariant(a[i - 1]) == char.ToLowerInvariant(b[j - 1]) ? 0 : 1;
                cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }
            (prev, cur) = (cur, prev);
        }
        return prev[b.Length];
    }

    static JsonObject? FindBy(JsonArray? items, string key, string value)
        => items?.OfType<JsonObject>().FirstOrDefault(o => string.Equals(TextOf(o[key]), value, StringComparison.Ordinal));

    static string JoinIds(JsonArray items, string key)
        => string.Join(", ", items.OfType<JsonObject>().Select(o => TextOf(o[key])).Where(s => !string.IsNullOrEmpty(s)));

    /// <summary>写/改 .env 里某个 key 变量的值(秘密)。不存在则追加,存在则替换。</summary>
    public static void SaveEnvKey(string envPath, string keyName, string keyValue)
    {
        var lines = new List<string>();
        var found = false;
        if (File.Exists(envPath))
        {
            foreach (var line in File.ReadAllLines(envPath))
            {
                var eq = line.IndexOf('=');
                if (eq >= 0 && line[..eq].Trim() == keyName)
                {
                    lines.Add($"{keyName}={keyValue}");
                    found = true;
                }
                else
                {
                    lines.Add(line);
                }
            }
        }
        if (!found)
            lines.Add($"{keyName}={keyValue}");
        File.WriteAllText(envPath, string.Join("\n", lines) + "\n");
    }

    /// <summary>记 providers.json 和 .env 的路径,供 admin API 写入用。</summary>
    public static string GetConfigPath(string repoRoot) => Path.Combine(repoRoot, "config", "providers.json");
    public static string GetEnvPath(string repoRoot) => Path.Combine(repoRoot, ".env");

    /// <summary>
    /// 实际生效的配置文件路径（admin 写入口用）：<see cref="LoadDoc"/> 在同目录存在
    /// providers.local.json（开发者私有整份覆盖档）时优先读它——写入口必须落盘同一份，
    /// 否则设置页保存的配置热重载后不生效。无覆盖档 = providers.json 本身。
    /// </summary>
    public static string GetEffectiveConfigPath(string configPath)
    {
        var localPath = Path.Combine(
            Path.GetDirectoryName(configPath) ?? "", LocalOverrideFileName);
        return File.Exists(localPath) ? localPath : configPath;
    }

    public sealed class ProvidersDoc
    {
        public List<Provider> Providers { get; set; } = new();
    }
}

/// <summary>
/// 局部补丁的结果。Error 非空=整份补丁被拒、文件一个字节没动(校验先于写入);
/// Changed 是实际改动的点(空 = 补丁合法但无变化,同样不落盘);
/// UnknownCapabilityKeys 是 capabilities 里本类未声明、按 [JsonExtensionData] 原样写入的键——回报但不拦截。
/// </summary>
public sealed class ProviderPatchResult
{
    public bool Ok { get; set; }
    public string? Error { get; set; }
    public List<string> Changed { get; } = new();
    public List<string> UnknownCapabilityKeys { get; } = new();
}

/// <summary>运行时配置 bundle:Provider 列表 + 用户偏好 + env 字典(key 值)。
/// 全程只在启动时构造一次;改配置 = 换内容不换实例——TaskRegistry/Agent/提交服务都长期持有这个引用,
/// 换实例等于它们还看旧配置。</summary>
public sealed class ProviderConfigBundle
{
    public List<Provider> Providers { get; set; } = new();
    /// <summary>用户偏好的功能型默认模型（来自 user_prefs.json defaults；null=未指定）。唯一读取入口 ProviderModelResolver.ResolveConfiguredText。</summary>
    public UserDefaults? Defaults { get; set; }
    public Dictionary<string, string> Env { get; set; } = new();
    /// <summary>providers.json 绝对路径(admin API 写入 + 热重载监听用)。</summary>
    public string ConfigPath { get; set; } = "";
    /// <summary>user_prefs.json 绝对路径(偏好写入 + 热重载监听用)。</summary>
    public string PrefsPath { get; set; } = "";
    /// <summary>.env 绝对路径(admin API 写 key + 热重载监听用)。</summary>
    public string EnvPath { get; set; } = "";

    /// <summary>
    /// 把一份新配置换到运行态(启动/admin 写盘后/文件热重载共用的唯一入口)。
    /// **整体换引用,不 Clear+AddRange**:读方散在各处(HTTP 请求、任务线程、Agent)且不加锁,
    /// 就地清空会让并发请求撞进"列表空着"的窗口——provider 查不到,报一个跟真实原因无关的错。
    /// 换引用是原子的:读方要么看到旧配置、要么看到新配置,不存在中间态。
    /// </summary>
    public void Apply(List<Provider> providers, UserDefaults? defaults, Dictionary<string, string> env)
    {
        Providers = providers;
        Defaults = defaults;
        Env = env;
    }
}
