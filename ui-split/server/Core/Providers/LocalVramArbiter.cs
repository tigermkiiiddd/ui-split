using System.Linq;
using System.Threading.Tasks;
using SpritePipeline.Core.Config;

namespace SpritePipeline.Core.Providers;

/// <summary>提交本地推理任务前的显存仲裁结果。</summary>
public sealed class VramArbitrationResult
{
    /// <summary>目标家族（comfyui / none）。</summary>
    public string TargetFamily { get; set; } = "none";
    /// <summary>是否发生了清理动作（有对端模型被卸载/释放）。</summary>
    public bool Cleaned { get; set; }
    /// <summary>给人看的中文摘要（进 PipeLog）。</summary>
    public string Summary { get; set; } = "";
}

/// <summary>
/// 本地推理显存仲裁。ui-split 只有一种本地推理家族（ComfyUI 图通道）——老仓库的
/// llama 文本家族与内嵌抠图引擎都随裁剪移除，不再有跨家族的显存争抢，本类只剩
/// 家族判定（本地 GPU 闸门用它决定要不要排队）。清理动作已无对端可清，直接放行。
/// </summary>
public static class LocalVramArbiter
{
    /// <summary>本地推理目标家族：none=云端（不占本地显存，无需仲裁）。</summary>
    public enum Family { None, ComfyUi }

    /// <summary>按 provider 的 adapter 判定家族：有 comfyui* adapter → ComfyUI；其余（云端）= none。</summary>
    public static Family FamilyOf(Provider p)
    {
        if (p.Models.Any(m => m.Adapter?.StartsWith("comfyui", System.StringComparison.OrdinalIgnoreCase) == true))
            return Family.ComfyUi;
        return Family.None;
    }

    /// <summary>
    /// 提交目标 provider 前的显存仲裁（await，best-effort，不抛异常）。
    /// 目标=云端 → 直接放行；目标=本地 ComfyUI → 同家族之外没有其它本地推理家族，
    /// 无对端可清，放行（多个 ComfyUI 任务之间的串行由 LocalGpuGate 负责，不归这里）。
    /// </summary>
    public static Task<VramArbitrationResult> EnsureForTargetAsync(
        ProviderConfigBundle config, Provider target, System.Threading.CancellationToken ct)
    {
        var targetFamily = FamilyOf(target);
        var result = new VramArbitrationResult
        {
            TargetFamily = targetFamily.ToString().ToLowerInvariant(),
            Cleaned = false,
            Summary = targetFamily == Family.None
                ? "非本地推理目标，跳过显存仲裁"
                : $"为 {target.ProviderId}(comfyui) 提交：无跨家族对端（ui-split 只有 ComfyUI 一种本地推理），无需清理",
        };
        return Task.FromResult(result);
    }
}
