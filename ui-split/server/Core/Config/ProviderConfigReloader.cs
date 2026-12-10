using System;
using System.Collections.Generic;
using System.IO;
using SpritePipeline.Core.Logging;
using SpritePipeline.Core.Providers;

namespace SpritePipeline.Core.Config;

/// <summary>
/// 「把 providers.json + .env 读进运行态 bundle」的唯一入口。三条路共用它：
/// 启动装配、admin 接口写盘之后、文件变更热重载。
///
/// 为什么必须收成一条：免鉴权纠偏（判据在 ProviderRegistry，属 adapter 知识）也得在每条路上施加。
/// 启动时纠偏过一次、内存里 keyEnvVar 是空的，若热重载只是把文件原样读回来，手改一次就把
/// 纠偏结果顶掉——提交时硬 400，查半天查不到原因。
/// </summary>
public static class ProviderConfigReloader
{
    /// <summary>一次重载的结果。Ok=false 时 bundle 一个字节没动（旧配置继续用）。</summary>
    public sealed class Result
    {
        public bool Ok { get; set; }
        public string? Error { get; set; }
        public int ProviderCount { get; set; }
        /// <summary>被免鉴权纠偏剥离了 keyEnvVar 的 providerId（已在换进 bundle 之前剥离）。</summary>
        public List<string> StrippedKeyEnvVars { get; } = new();
        /// <summary>带 key 的模型数（env 里查得到值的），用于日志一眼看出 .env 是否也跟着生效。</summary>
        public int ProvidersWithKey { get; set; }
    }

    /// <summary>
    /// 读盘 → 免鉴权纠偏 → 换进运行态 bundle。providers.json / user_prefs.json / .env 三个文件一次读全、一次换入。
    /// 任一文件读/解析失败都**不碰 bundle**：手改到一半的半截文件（编辑器截断重写）绝不能在库里生效。
    /// </summary>
    public static Result Reload(ProviderConfigBundle bundle, Providers.ProviderRegistry? registry)
    {
        var result = new Result();
        if (string.IsNullOrEmpty(bundle.ConfigPath))
        {
            result.Error = "providers.json 路径未设置";
            return result;
        }
        try
        {
            var doc = ProviderConfigLoader.LoadDoc(bundle.ConfigPath);
            var prefs = UserPrefsStore.Load(bundle.PrefsPath);
            var env = ProviderConfigLoader.LoadEnv(bundle.EnvPath);
            var providers = doc.Providers;
            if (registry != null)
                result.StrippedKeyEnvVars.AddRange(registry.SanitizeKeyEnvVars(providers));
            result.ProviderCount = providers.Count;
            result.ProvidersWithKey = providers.FindAll(p =>
                !string.IsNullOrEmpty(p.KeyEnvVar)
                && env.TryGetValue(p.KeyEnvVar, out var v)
                && !string.IsNullOrEmpty(v)).Count;
            bundle.Apply(providers, prefs.Defaults, env);
            result.Ok = true;
            return result;
        }
        catch (Exception ex)
        {
            result.Error = ex.Message;
            return result;
        }
    }
}
