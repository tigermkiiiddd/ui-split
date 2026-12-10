using System;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using SpritePipeline.Core.Logging;

namespace SpritePipeline.Core.Config;

/// <summary>
/// 用户偏好文件 config/user_prefs.json 的文档形状（2026-11-27 拆出，A10）。
/// 与 providers.json（模型配置，平台托管时只读）分开存：偏好是用户自己的选择，配置可能被平台锁住。
/// 目前只有功能型默认模型：defaults.text（缺省文本模型的唯一来源，入口 ProviderModelResolver.ResolveConfiguredText）。
/// </summary>
public sealed class UserPrefs
{
    public UserDefaults? Defaults { get; set; }
}

/// <summary>功能型默认模型。text=null 表示未指定（相关功能明确报错要求先选，无兜底）。</summary>
public sealed class UserDefaults
{
    public TextModelDefault? Text { get; set; }
}

public sealed class TextModelDefault
{
    public string? ProviderId { get; set; }
    public string? ModelId { get; set; }
}

/// <summary>
/// user_prefs.json 的读、写、一次性迁移。读/写都是本文件的唯一口，热重载由 ProviderConfigReloader 统一驱动。
/// </summary>
public static class UserPrefsStore
{
    public const string FileName = "user_prefs.json";

    static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    static readonly JsonSerializerOptions WriteOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string GetPath(string repoRoot) => Path.Combine(repoRoot, "config", FileName);

    /// <summary>读 user_prefs.json。文件不存在 = 没有任何偏好（空对象，合法）；存在但读不动/解析失败 = 抛异常，由调用方整次重载作废。</summary>
    public static UserPrefs Load(string path)
    {
        if (!File.Exists(path)) return new UserPrefs();
        var json = File.ReadAllText(path);
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidDataException("user_prefs.json 是空文件");
        return Parse(json);
    }

    /// <summary>解析偏好报文（设置页 PUT 的 body 与文件共用同一形状）。非法 JSON 抛 JsonException。</summary>
    public static UserPrefs Parse(string json)
        => JsonSerializer.Deserialize<UserPrefs>(json, JsonOpts)
           ?? throw new InvalidDataException("user_prefs.json 解析为空");

    /// <summary>整份覆盖写入（tmp + File.Move 原子替换，覆盖前留单份 .bak）。defaults 节总是落盘，text=null 即"未指定"。</summary>
    public static void Save(string path, UserPrefs prefs)
    {
        var prefsObj = new UserPrefs { Defaults = prefs.Defaults ?? new UserDefaults() };
        var json = JsonSerializer.Serialize(prefsObj, WriteOpts) + "\n";
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        if (File.Exists(path))
            File.Copy(path, path + ".bak", overwrite: true);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, json, new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>
    /// 一次性迁移（2026-11-27）：旧版把 defaults 放在 providers.json 顶层。
    /// - user_prefs.json 不存在且 providers.json 有顶层 defaults：把它原样搬进 user_prefs.json，
    ///   再从 providers.json **只删掉 defaults 那一段**（其余字节原样保留，含 CRLF 与 provider/model 条目）。
    /// - user_prefs.json 已存在而 providers.json 仍残留 defaults：不动任何文件，记 WARN（残留键被忽略，以 user_prefs.json 为准）。
    /// - 其它情况：无事可做。
    /// 返回是否真的迁移了（便于测试与日志）。
    /// </summary>
    public static bool MigrateFromProviders(string providersPath, string prefsPath)
    {
        if (!File.Exists(providersPath)) return false;
        var bytes = File.ReadAllBytes(providersPath);
        var bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
        var span = (bom == 0 ? bytes : bytes[bom..]).AsSpan();
        var found = FindTopLevelDefaults(span);
        if (found is not { } range) return false;

        if (File.Exists(prefsPath))
        {
            PipeLog.Warn("Config", $"providers.json 仍残留顶层 defaults（已迁往 user_prefs.json，残留键被忽略）: {providersPath}");
            return false;
        }

        // defaults 节的 JSON 原文 → 解析成偏好文档，再整份写入 user_prefs.json（先写新文件，保证失败时旧文件仍完整）。
        var defaultsText = Encoding.UTF8.GetString(span[range.start..range.end]);
        var legacy = JsonNode.Parse("{" + defaultsText + "}") as JsonObject
            ?? throw new InvalidDataException("providers.json 的 defaults 节无法解析");
        var legacyDefaults = legacy["defaults"]?.ToJsonString() ?? "null";
        var prefs = Parse("{\"defaults\":" + legacyDefaults + "}");
        Save(prefsPath, prefs);

        // 再从 providers.json 删掉 defaults 段。
        var stripped = StripRange(span, range.start, range.end);
        var strippedText = Encoding.UTF8.GetString(stripped);
        // 结果必须仍是合法 JSON 且不再含顶层 defaults，否则不落盘。
        var check = JsonNode.Parse(strippedText) as JsonObject
            ?? throw new InvalidDataException("删除 defaults 后 providers.json 不是合法对象");
        if (check.ContainsKey("defaults") || check["providers"] is null)
            throw new InvalidDataException("删除 defaults 后 providers.json 结构异常，已放弃改写");

        File.Copy(providersPath, providersPath + ".bak", overwrite: true);
        var tmp = providersPath + ".tmp";
        var outBytes = new byte[bom + stripped.Length];
        if (bom > 0) Array.Copy(bytes, 0, outBytes, 0, bom);
        Array.Copy(stripped, 0, outBytes, bom, stripped.Length);
        File.WriteAllBytes(tmp, outBytes);
        File.Move(tmp, providersPath, overwrite: true);
        PipeLog.Info("Config", $"已迁移：providers.json 顶层 defaults → {prefsPath}（providers.json 其余内容原样保留，旧文件备份为 .bak）");
        return true;
    }

    /// <summary>
    /// 定位根对象里名为 defaults 的属性，返回其 [属性名起点, 值终点) 字节区间（相对传入 span）。
    /// 找不到返回 null。用 Utf8JsonReader 走 token，不反序列化整份，保证不改动别的字节。
    /// </summary>
    static (int start, int end)? FindTopLevelDefaults(ReadOnlySpan<byte> utf8)
    {
        var reader = new Utf8JsonReader(utf8, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip });
        var depth = 0;
        while (reader.Read())
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.StartObject:
                case JsonTokenType.StartArray:
                    depth++;
                    break;
                case JsonTokenType.EndObject:
                case JsonTokenType.EndArray:
                    depth--;
                    break;
                case JsonTokenType.PropertyName:
                    if (depth == 1 && reader.ValueTextEquals("defaults"))
                    {
                        var start = (int)reader.TokenStartIndex;
                        reader.Read();
                        reader.Skip();
                        return (start, (int)reader.BytesConsumed);
                    }
                    break;
            }
        }
        return null;
    }

    /// <summary>
    /// 删掉 [start,end) 这一属性，连同它与相邻逗号的分隔，保持其余字节不变。
    /// 前面有逗号 → 连前逗号一起删（…]，\r\n  "defaults":{…}\r\n} → …]\r\n}）；
    /// 它是首个属性 → 连后逗号与其后空白一起删。
    /// </summary>
    static byte[] StripRange(ReadOnlySpan<byte> utf8, int start, int end)
    {
        var from = start;
        var to = end;
        var j = start - 1;
        while (j >= 0 && IsWs(utf8[j])) j--;
        if (j >= 0 && utf8[j] == (byte)',')
        {
            from = j;
        }
        else
        {
            var k = end;
            while (k < utf8.Length && IsWs(utf8[k])) k++;
            if (k < utf8.Length && utf8[k] == (byte)',')
            {
                k++;
                while (k < utf8.Length && IsWs(utf8[k])) k++;
                to = k;
            }
        }
        var result = new byte[utf8.Length - (to - from)];
        utf8[..from].CopyTo(result);
        utf8[to..].CopyTo(result.AsSpan(from));
        return result;
    }

    static bool IsWs(byte b) => b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n';
}
