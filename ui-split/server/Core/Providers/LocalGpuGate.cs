using System.Threading;
using System.Threading.Tasks;

namespace SpritePipeline.Core.Providers;

/// <summary>
/// 本地 GPU 独占闸门：ComfyUI（生图/生视频/音乐）与本地 llama（文本/agent）共用同一块显卡，
/// 同一时刻只放一个「本地 GPU 任务」跑——排队者保持等待（任务保持 pending，前端显示「排队中…」），
/// 拿到锁才起跑。云端任务不经过它（不占本地显存，可并行）。
/// TaskRegistry 持有一把实例，三类使用者共享同一把锁：本地生成任务（RunGatedAsync，提交到轮询全程）、
/// agent run（run 级持锁——整轮 ReAct 持有，step 间不放，round 间释放）、promptAssist 等单发调用。
/// 重启续跑（TryResume）与正常提交同一条路径过闸；子代理整段跑在父 run 的锁里（继承持锁，不二次拿锁）。
/// </summary>
public sealed class LocalGpuGate
{
    readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>等待本地 GPU 空闲（排队）。ct 取消即抛出（调用方按取消处理）。</summary>
    public async Task WaitAsync(CancellationToken ct) => await _gate.WaitAsync(ct);

    /// <summary>释放本地 GPU（必须在拿到锁后成对调用，finally 里释放）。</summary>
    public void Release() => _gate.Release();
}