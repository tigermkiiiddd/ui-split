using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SpritePipeline.Core.Config;
using SpritePipeline.Core.Logging;
using SpritePipeline.Core.Providers;
using SpritePipeline.Core.Server;
using UiSplitServer.Db;

namespace UiSplitServer;

/// <summary>
/// Provider 设置路由（设置页 SettingsPanel，对齐原仓库 sprite-pipeline editor 的可配置方式）：
/// - PUT /api/admin/providers — **整份覆盖 providers.json**（保存报文只带 providers[]，顶层键 /
///   模型级 capabilities 由 SaveProviders 按旧文件保留；.bak 备份 + tmp 原子替换），落盘后经
///   ProviderConfigReloader.Reload 热生效（§12b：三条应用路径走同一入口）+ SSE scope=providers。
/// - PUT /api/admin/provider-key — 写 .env 里某个 key 变量（不回显），同样热生效。
/// - PATCH /api/admin/providers 不提供：设置页只有全量保存一种写法，不养第二套（§18）。
/// 本地单用户版（2026-12-10）：网页访问者就是运营者本人，多访客时代的「写入口 403」威胁模型
/// （改 baseUrl 窃 key）不再成立，写入口恢复为原仓库形态。key 永不回显（只有 hasKey 布尔）。
/// - PUT /api/user-prefs — 默认文本模型，存内存（见 UserPrefsOverlay），不写 user_prefs.json 基线。
/// </summary>
public sealed partial class StudioApp
{
    /// <summary>普通私有注册入口（StudioApp 无此 partial 声明位）：由 RegisterAgentRoutes 转调（同一 ctor 时序内注册完成）。</summary>
    void RegisterSettingsRoutes()
    {
        // PUT /api/admin/providers — 整份保存 providers.json（设置页「保存」按钮；全量编辑器语义）。
        Router.MapPut("/api/admin/providers", (req, ct) => Task.FromResult(SaveProvidersRoute(req)));

        // PUT /api/admin/provider-key — 写 .env 的 key（keyName 必须是合法环境变量名；值不回显不进日志）。
        Router.MapPut("/api/admin/provider-key", (req, ct) => Task.FromResult(SaveProviderKeyRoute(req)));

        // PUT /api/user-prefs  body { defaults: { text: { providerId, modelId } | null } }
        // **存内存**（UserPrefsOverlay），不写 user_prefs.json 基线：那个文件是运营者的基线配置，
        // 网页写它会改服务器默认；且它会触发 ProviderConfigWatcher 热重载。选择进程重启即清（重选即可）。
        // 校验与运行时同一条规则（ResolveConfiguredText）：指向未知 provider / 非文本模型一律 400，不存坏值。
        Router.MapPut("/api/user-prefs", (req, ct) =>
        {
            UserPrefs prefs;
            try
            {
                prefs = UserPrefsStore.Parse(req.Body);
            }
            catch (System.Text.Json.JsonException ex)
            {
                return Task.FromResult(Json(400, new { error = "bad body: " + ex.Message }));
            }
            var text = prefs.Defaults?.Text;
            if (text != null)
            {
                if (string.IsNullOrWhiteSpace(text.ProviderId) || string.IsNullOrWhiteSpace(text.ModelId))
                    return Task.FromResult(Json(400, new { error = "defaults.text 需要同时给出 providerId 与 modelId（不选请传 text: null）" }));
                var (_, _, err) = Config.ResolveConfiguredText(text.ProviderId, text.ModelId);
                if (err != null)
                    return Task.FromResult(Json(400, new { error = err }));
            }
            UserPrefsOverlay.Set(text == null ? null : new UserDefaults { Text = text });
            Publish("providers");
            PipeLog.Info("Prefs", $"默认文本模型已更新 text={(text == null ? "未指定（回落基线）" : $"{text.ProviderId}/{text.ModelId}")}");
            return Task.FromResult(Json(200, new { ok = true }));
        });
    }

    /// <summary>
    /// PUT /api/admin/providers：原始报文直接交给 <see cref="ProviderConfigLoader.SaveProviders"/>
    /// （整份覆盖 + 保留报文没带的键 + .bak + 原子替换），落盘前按免鉴权纠偏把 keyless provider 的
    /// keyEnvVar 置空（原仓库口径：运行态 SanitizeKeyEnvVars 剥掉的，落盘同步体现），成功后
    /// Reload 热生效并广播；重载失败 = 已写入但没生效，如实 500（文件是好的，重开即用）。
    /// 报文预检用 <see cref="ProviderConfigLoader.ParseProvidersBody"/>（类型不符给出第一处错位）。
    /// </summary>
    ApiResponse SaveProvidersRoute(ApiRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.Body))
            return Json(400, new { error = "保存报文为空" });
        List<Provider>? providers;
        var rawBody = req.Body;
        try
        {
            providers = ProviderConfigLoader.ParseProvidersBody(req.Body);
            if (providers == null)
                return Json(400, new { error = "保存报文缺少合法的 providers 数组（providerId / models / capabilities 形状不符，见面板编辑区的第一处红字）" });
            // 先按现盘跑一遍纠偏，拿到被剥的 keyEnvVar 名单（keyless provider 的 keyEnvVar 落盘置空）。
            var pre = ProviderConfigReloader.Reload(Config, Providers);
            if (pre.Ok && pre.StrippedKeyEnvVars.Count > 0)
                rawBody = ProviderConfigLoader.WithEmptyKeyEnvVars(rawBody, pre.StrippedKeyEnvVars);
            // 落盘目标 = 实际生效的那份（存在 providers.local.json 私有覆盖档时写它，
            // 与 LoadDoc 的读取优先级一致——否则设置页保存的配置热重载后不生效）。
            var effectivePath = ProviderConfigLoader.GetEffectiveConfigPath(Config.ConfigPath);
            ProviderConfigLoader.SaveProviders(effectivePath, rawBody);
        }
        catch (InvalidDataException ex)
        {
            PipeLog.Warn("Providers", $"providers.json 保存被拒: {ex.Message}");
            return Json(400, new { error = ex.Message });
        }
        catch (System.Text.Json.JsonException ex)
        {
            PipeLog.Warn("Providers", $"providers.json 保存被拒（报文不是合法 JSON）: {ex.Message}");
            return Json(400, new { error = "保存报文不是合法 JSON：" + ex.Message });
        }
        catch (Exception ex)
        {
            PipeLog.Error("Providers", $"providers.json 落盘失败: {ex.Message}");
            return Json(500, new { error = "providers.json 写入失败：" + ex.Message });
        }
        var applied = ProviderConfigReloader.Reload(Config, Providers);
        if (!applied.Ok)
        {
            PipeLog.Error("Providers", $"providers.json 已写入但重载失败（旧配置继续跑）: {applied.Error}");
            return Json(500, new { error = "已写入，但重载失败: " + applied.Error });
        }
        PipeLog.Info("Providers", $"providers.json 已保存 providers={providers.Count}（网页整份保存，热生效）");
        Publish("providers");
        return Json(200, new { ok = true, providers = providers.Count });
    }

    /// <summary>
    /// PUT /api/admin/provider-key：body { keyName, keyValue }。keyName 必须是合法环境变量名
    /// （字母/数字/下划线，不以数字开头）——它要进 .env，坏名会让 env 解析错位；值原样写、不进日志。
    /// </summary>
    ApiResponse SaveProviderKeyRoute(ApiRequest req)
    {
        var body = ParseBody(req.Body);
        var keyName = body.ValueKind == System.Text.Json.JsonValueKind.Object
            && body.TryGetProperty("keyName", out var kn) && kn.ValueKind == System.Text.Json.JsonValueKind.String
            ? kn.GetString() : null;
        var keyValue = body.ValueKind == System.Text.Json.JsonValueKind.Object
            && body.TryGetProperty("keyValue", out var kv) && kv.ValueKind == System.Text.Json.JsonValueKind.String
            ? kv.GetString() : null;
        if (string.IsNullOrWhiteSpace(keyName) || keyValue == null)
            return Json(400, new { error = "keyName 与 keyValue 必填（keyValue 允许空串=清空该 key）" });
        if (!IsSafeEnvKeyName(keyName!))
            return Json(400, new { error = $"keyName 不是合法环境变量名: {keyName}（只允许字母/数字/下划线，且不以数字开头）" });
        try
        {
            ProviderConfigLoader.SaveEnvKey(Config.EnvPath, keyName!, keyValue);
        }
        catch (Exception ex)
        {
            PipeLog.Error("Providers", $".env 写入失败 ({keyName}): {ex.Message}");
            return Json(500, new { error = ".env 写入失败：" + ex.Message });
        }
        var applied = ProviderConfigReloader.Reload(Config, Providers);
        if (!applied.Ok)
        {
            PipeLog.Error("Providers", $".env 已写入但重载失败（旧配置继续跑）: {applied.Error}");
            return Json(500, new { error = "已写入，但重载失败: " + applied.Error });
        }
        PipeLog.Info("Providers", $".env key 已更新 keyName={keyName}（值不落日志）");
        Publish("providers");
        return Json(200, new { ok = true });
    }

    /// <summary>环境变量名白名单：与 .env 解析口径一致（KEY_NAME=VALUE 的左半段）。</summary>
    static bool IsSafeEnvKeyName(string name)
        => name.Length > 0
           && (char.IsLetter(name[0]) || name[0] == '_')
           && name.All(c => char.IsLetterOrDigit(c) || c == '_');

    /// <summary>生效的默认文本模型（内存覆盖层 &gt; user_prefs.json 基线）：GET /api/user-prefs 用。</summary>
    UserDefaults? EffectiveDefaults()
        => UserPrefsOverlay.Get() ?? Config.Defaults;
}
