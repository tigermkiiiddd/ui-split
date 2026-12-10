using System;

namespace SpritePipeline.Core.Canvases;

/// <summary>
/// 草稿文档每次成功写入（推步、撤销、重做、视图标记、开草稿）后的通知。无步写（<see cref="LayerDraftService.WriteDocNoStep"/>）不通知，
/// 系统自己的修复写不回灌给自己。拆 UI 作业服务实现它：维护工作底图备份、工作底图丢了就自动放回。
/// </summary>
public interface ILayerDraftWriteObserver
{
    void OnDraftWritten(LayerDraftKey key, LayerDraft draft);
}

/// <summary>
/// 草稿写入观察者的转发器：草稿服务与观察者（拆 UI 服务）又互相依赖（拆 UI 服务要经草稿服务记步），
/// 两者不能在构造期互相引用——这里经 resolve 懒取观察者，写入时才解析。resolve 返回 null = 没有观察者。
/// </summary>
public sealed class LayerDraftWriteRelay : ILayerDraftWriteObserver
{
    readonly Func<ILayerDraftWriteObserver?> _resolve;

    public LayerDraftWriteRelay(Func<ILayerDraftWriteObserver?> resolve)
        => _resolve = resolve ?? throw new ArgumentNullException(nameof(resolve));

    public void OnDraftWritten(LayerDraftKey key, LayerDraft draft) => _resolve()?.OnDraftWritten(key, draft);
}
