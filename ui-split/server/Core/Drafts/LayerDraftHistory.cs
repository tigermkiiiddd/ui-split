using System;
using System.Collections.Generic;
using System.Linq;

namespace SpritePipeline.Core.Canvases;

/// <summary>
/// 草稿操作栈（撤销/重做历史）的进程内存持有者。
/// 用户定稿（2026-11-16）：「恢复栈不应该落盘吧 这个玩意儿只能存内存」——操作栈（每步 docBefore/docAfter + 游标）
/// 只在后端进程内存里，不进库、不落盘；草稿正文（文档 + revision + 会话状态）仍落库。后端重启 = 栈清空（撤销深度 0），当前文档原样保留。
///
/// 单例：由宿主（StudioApp 侧装配）持有一份，注入 <see cref="LayerDraftService"/>。
/// 编辑器与拆 UI 流水线共用这同一份栈（它们都经 LayerDraftService 推步/撤销）。
///
/// 一致性：栈的推进必须与草稿 CAS 落库在同一把 <see cref="Gate"/> 下完成（服务层负责），落库失败则栈不动。
/// 预算：每份草稿的步数与字节（docBefore + docAfter 的字符数之和）超限时，从**最旧的已应用步**开始淘汰，游标同步前移。
/// 只淘汰游标之前的步：重做分支（游标之后）不能丢，否则游标与文档对不上。
/// </summary>
public sealed class LayerDraftHistory
{
    /// <summary>每份草稿最多保留的步数（与前端 useEditorLoop.ts 的 UNDO_MAX_STEPS 同值；前端只剩本地回退路径用它）。</summary>
    public const int DefaultMaxSteps = 50;

    /// <summary>每份草稿的字节预算（与前端 useEditorLoop.ts 的 UNDO_MAX_BYTES 同值）。后端计的是文档 JSON 字符数，像素早已是 blob 引用、不计入。</summary>
    public const long DefaultMaxBytes = 256L * 1024 * 1024;

    readonly int _maxSteps;
    readonly long _maxBytes;
    readonly Dictionary<LayerDraftKey, LayerDraftHistoryState> _byKey = new();

    public LayerDraftHistory(int maxSteps = DefaultMaxSteps, long maxBytes = DefaultMaxBytes)
    {
        if (maxSteps < 1) throw new ArgumentOutOfRangeException(nameof(maxSteps));
        if (maxBytes < 1) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        _maxSteps = maxSteps;
        _maxBytes = maxBytes;
    }

    /// <summary>
    /// 写路径的同步锁。草稿服务在它之下读草稿行、CAS 落库、提交栈，三者同进同退；本类自身的读写也都经它。
    /// 锁内不做慢操作（读图、磁盘 IO 之外的重活）。
    /// </summary>
    public object Gate { get; } = new();

    /// <summary>取一份草稿的栈快照；没有记录 = 空栈、游标 0。</summary>
    public LayerDraftHistoryState Get(LayerDraftKey key)
    {
        lock (Gate)
            return _byKey.TryGetValue(key, out var state) ? state : LayerDraftHistoryState.Empty;
    }

    /// <summary>
    /// 提交一份草稿的新栈状态（调用方须持有 <see cref="Gate"/>，且草稿已在库里 CAS 成功）。
    /// 超预算时淘汰最旧的已应用步；返回淘汰后的真实状态（游标已按淘汰数前移）。空栈不留记录。
    /// </summary>
    public LayerDraftHistoryState Commit(LayerDraftKey key, IReadOnlyList<LayerDraftStep> steps, int cursor)
    {
        if (steps == null) throw new ArgumentNullException(nameof(steps));
        if (cursor < 0 || cursor > steps.Count) throw new ArgumentOutOfRangeException(nameof(cursor), "游标越界");

        lock (Gate)
        {
            var list = steps.ToList();
            var c = cursor;
            var bytes = list.Sum(BytesOf);
            while (c > 0 && list.Count > 1 && (list.Count > _maxSteps || bytes > _maxBytes))
            {
                bytes -= BytesOf(list[0]);
                list.RemoveAt(0);
                c--;
            }

            if (list.Count == 0)
            {
                _byKey.Remove(key);
                return LayerDraftHistoryState.Empty;
            }
            var committed = new LayerDraftHistoryState(list.ToArray(), c);
            _byKey[key] = committed;
            return committed;
        }
    }

    /// <summary>清掉一份草稿的栈（草稿删除、或新建草稿时）。</summary>
    public void Remove(LayerDraftKey key)
    {
        lock (Gate)
            _byKey.Remove(key);
    }

    static long BytesOf(LayerDraftStep s) => (long)s.DocBefore.Length + s.DocAfter.Length;
}

/// <summary>一份草稿的操作栈快照：Steps 为只读副本，Cursor = 已应用步数（0..Steps.Count）。</summary>
public sealed record LayerDraftHistoryState(IReadOnlyList<LayerDraftStep> Steps, int Cursor)
{
    public static readonly LayerDraftHistoryState Empty = new(Array.Empty<LayerDraftStep>(), 0);
}
