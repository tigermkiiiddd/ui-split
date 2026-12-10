using System.Threading;
using System.Threading.Tasks;
using SpritePipeline.Core.Config;

namespace SpritePipeline.Core.Providers;

/// <summary>
/// 任务式图生图 Provider 接口(第 4 个 provider 家族)。与 IVideoProvider 同形(提交→轮询),但结果是图片字节。
///
/// 与 IImageProvider 刻意分开:有些图生图模型(如 RunningHub dola-Seedream)厂商协议是异步任务,
/// 提交拿 provider 任务 id → 轮询状态 → 成功后取字节。塞进 IImageProvider.GenerateAsync 内部偷跑
/// poll 循环 = 在新 provider 里塞垫片(AGENTS.md §2 禁止)。所以独立抽象,生命周期对齐厂商真相。
///
/// t2i/i2i 分叉等厂商协议细节由各 Provider 实现自己处理,接口不感知。
/// </summary>
public interface IImageTaskProvider
{
    /// <summary>协议适配器标识,如 "runninghub_image_task"。</summary>
    string Adapter { get; }

    /// <summary>提交生成任务,返回厂商侧任务 id(不阻塞,不等成图)。</summary>
    Task<string> SubmitAsync(
        ImageTaskRequest request,
        Provider provider,
        ProviderModel model,
        ProviderSecret secret,
        CancellationToken ct = default);

    /// <summary>轮询厂商任务状态。Succeeded 时带 DownloadBytes 取字节回调(下载由 TaskRegistry 发起,发起前置「下载中」)。</summary>
    Task<ImageTaskPollResult> PollAsync(
        string providerTaskId,
        Provider provider,
        ProviderModel model,
        ProviderSecret secret,
        CancellationToken ct = default);
}
