using System.Collections.Generic;
using System.Linq;
using SpritePipeline.Core.Config;

namespace SpritePipeline.Core.Providers;

/// <summary>免鉴权适配器标记:实现者完全不使用 API key(本地 HTTP 如 ComfyUI、本地 mock)。
/// 装载/保存配置时据此剥离误配到本地服务商上的 keyEnvVar——否则"keyEnvVar 非空=必须配 key"
/// 的校验会让本地服务商在提交时硬 400(真实事故:设置页曾给空 keyEnvVar 强补默认 env 名)。</summary>
public interface IKeylessProvider
{
}

/// <summary>
/// 按 model.adapter 查找对应 Adapter(图像一次性/图像任务式/文本三族,生命周期不同,分开注册)。
/// ui-split 承载图片通道与文本通道（内置拆层 agent 的 ReAct 循环不经 registry 直连 OpenAI 兼容端点；
/// 文本 adapter 承载提示词辅助类同步 chat，并让 GET /api/providers 的 adapters.text 有数据源）。
/// 视频/音频族随老仓库裁掉,配置里残留的对应模型解析时直接报"无适配器"。
/// 调用方流程:providerId + modelId 找到 (provider, model) → 用 model.Adapter 在这里找适配器实例,
/// 用 provider 的 baseUrl/secret 执行。
/// </summary>
public sealed class ProviderRegistry
{
    readonly Dictionary<string, IImageProvider> _byAdapter = new();
    readonly Dictionary<string, IImageTaskProvider> _imageTaskByAdapter = new();
    readonly Dictionary<string, ITextProvider> _textByAdapter = new();
    readonly HashSet<string> _keylessAdapters = new(System.StringComparer.Ordinal);

    public void Register(IImageProvider provider)
    {
        _byAdapter[provider.Adapter] = provider;
        if (provider is IKeylessProvider) _keylessAdapters.Add(provider.Adapter);
    }

    public IImageProvider? Find(string adapter) => _byAdapter.TryGetValue(adapter, out var p) ? p : null;

    public void Register(IImageTaskProvider provider)
    {
        _imageTaskByAdapter[provider.Adapter] = provider;
        if (provider is IKeylessProvider) _keylessAdapters.Add(provider.Adapter);
    }

    public IImageTaskProvider? FindImageTask(string adapter) => _imageTaskByAdapter.TryGetValue(adapter, out var p) ? p : null;

    public void Register(ITextProvider provider)
    {
        _textByAdapter[provider.Adapter] = provider;
        if (provider is IKeylessProvider) _keylessAdapters.Add(provider.Adapter);
    }

    public ITextProvider? FindText(string adapter) => _textByAdapter.TryGetValue(adapter, out var p) ? p : null;

    /// <summary>剥离免鉴权适配器上误配的 keyEnvVar(见 <see cref="IKeylessProvider"/>)。
    /// 只有 provider 的全部模型都挂在免鉴权适配器上才清理;混合(云+本地)不动,交由提交校验正常把关。
    /// 返回被清理的 providerId 清单,调用方负责告警。</summary>
    public List<string> SanitizeKeyEnvVars(IList<Provider> providers)
    {
        var stripped = new List<string>();
        foreach (var p in providers)
        {
            if (string.IsNullOrEmpty(p.KeyEnvVar) || p.Models.Length == 0) continue;
            if (!p.Models.All(m => _keylessAdapters.Contains(m.Adapter))) continue;
            p.KeyEnvVar = "";
            stripped.Add(p.ProviderId);
        }
        return stripped;
    }

    /// <summary>已注册的 adapter 清单(GET /api/providers 附带,前端 adapter 下拉的数据源,不写死)。</summary>
    public string[] ImageAdapters => _byAdapter.Keys.OrderBy(k => k, System.StringComparer.Ordinal).ToArray();
    public string[] ImageTaskAdapters => _imageTaskByAdapter.Keys.OrderBy(k => k, System.StringComparer.Ordinal).ToArray();
    public string[] TextAdapters => _textByAdapter.Keys.OrderBy(k => k, System.StringComparer.Ordinal).ToArray();
}
