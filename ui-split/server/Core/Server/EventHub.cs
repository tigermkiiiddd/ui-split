using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SpritePipeline.Core.Server;

/// <summary>
/// 变更事件总线(棒3)。后端唯一写入口写完即播,前端经 GET /api/events 一条 SSE 订阅拿全部变更。
///
/// 事件契约(data JSON,字段级,棒4 前端按此对接):
///   id: &lt;seq&gt;  (SSE 行,= data.seq,前端断线重连用 Last-Event-ID 或 ?since= 补发)
///   data: {"seq":N,"scope":"tasks|canvases|projects|storyboards|gen|sync|agent","projectId":"...","canvasId":"...?","taskId":"...?"}
///   - scope=sync(棒4 补):Godot 适配器 /notify/*(文件系统/选中变化)写完即播,FileTree/跟随编辑器经它刷新。
///   - scope=agent:Agent 进度心跳;taskId=runId,agentKind=started|step|final|error;正文经 GET /api/agent/run 回源。
///   - scope=reset:缓冲盖不住缺口时服务端先发的一条合成事件,前端收到后全量重取;
///     其 projectId/canvasId/taskId 为 null,seq=发出时最新 seq(前端以此为新基线)。
///   - projectId/canvasId/taskId 按 scope 给,不适用为 null。
///
/// 内存环形缓冲 1000 条:?since= 补发缺口;盖不住 → reset 语义。
/// 订阅者各自持有有界队列(256),慢消费者挤爆时丢最旧并置 reset 标记(不断连,前端自行重取)。
/// 心跳由 SSE 写循环负责(不在本类):15s 一行 ": ping"。
/// </summary>
public sealed class EventHub
{
    /// <summary>一条变更事件。Scope: tasks / canvases / projects / storyboards / gen / reset / agent。</summary>
    public sealed record PipelineEvent(
        long Seq,
        string Scope,
        string? ProjectId,
        string? CanvasId,
        string? TaskId,
        long? Rev = null,
        string? CommandId = null,
        /// <summary>scope=agent：started|step|final|error|token（进度心跳；正文经 GET 回源）。</summary>
        string? AgentKind = null,
        /// <summary>
        /// 事件负载（JSON 字符串）。除 agent token 流外保持 null；
        /// 前端按 scope/agentKind 自行解析。
        /// </summary>
        string? Payload = null);

    const int BufferCapacity = 1000;    // 环形缓冲:?since= 补发上限
    const int SubQueueCapacity = 256;   // 单订阅者积压上限,挤爆 → 丢最旧 + reset 标记

    readonly object _gate = new();
    readonly Queue<PipelineEvent> _buffer = new();
    readonly List<Subscription> _subs = new();
    long _lastSeq;

    /// <summary>当前最新 seq(未发布过 = 0)。reset 事件的 seq 取它。</summary>
    public long CurrentSeq { get { lock (_gate) return _lastSeq; } }

    /// <summary>唯一写入口播一条变更。seq 单调递增。</summary>
    public void Publish(
        string scope,
        string? projectId,
        string? canvasId = null,
        string? taskId = null,
        long? rev = null,
        string? commandId = null,
        string? agentKind = null,
        string? payload = null)
    {
        lock (_gate)
        {
            var ev = new PipelineEvent(++_lastSeq, scope, projectId, canvasId, taskId, rev, commandId, agentKind, payload);
            _buffer.Enqueue(ev);
            if (_buffer.Count > BufferCapacity) _buffer.Dequeue();
            foreach (var s in _subs) s.Offer(ev);
        }
    }

    /// <summary>当前订阅数(日志用)。</summary>
    public int SubscriberCount { get { lock (_gate) return _subs.Count; } }

    /// <summary>造一条 reset 合成事件(seq=当前最新,前端全量重取后以它为新基线)。</summary>
    public PipelineEvent MakeReset() => new(CurrentSeq, "reset", null, null, null);

    /// <summary>
    /// 订阅。since&gt;0 时 out replay = 缓冲里 seq&gt;since 的补发段;
    /// 缓冲盖不住缺口(最旧一条已晚于 since+1)→ out needReset=true,调用方先写 reset 再写补发段。
    /// since=0(首连)= 不补发,只收新事件。
    /// tenantId = 订阅者的租户(未登录 null);投递时由调用方按事件归属过滤(见 Subscription.TenantId)。
    /// </summary>
    public Subscription Subscribe(long since, string? tenantId, out List<PipelineEvent> replay, out bool needReset)
    {
        lock (_gate)
        {
            replay = since > 0
                ? _buffer.Where(e => e.Seq > since).ToList()
                : new List<PipelineEvent>();
            // since 大于当前序号说明后端进程已重启、内存序号归零；即使缓冲为空也必须
            // 明确发 reset，让前端丢掉旧基线，而不是永远等待一个不可能超过 since 的序号。
            needReset = since > 0 && (since > _lastSeq || (_buffer.Count > 0 && _buffer.Peek().Seq > since + 1));
            var sub = new Subscription(this, tenantId);
            _subs.Add(sub);
            return sub;
        }
    }

    /// <summary>一个订阅者。线程安全;Dispose 退订。</summary>
    public sealed class Subscription : IDisposable
    {
        readonly EventHub _hub;
        readonly Queue<PipelineEvent> _pending = new();
        readonly SemaphoreSlim _signal = new(0);
        bool _resetPending;
        bool _disposed;

        /// <summary>订阅者租户（订阅时记下）。hub 不解释它，投递层据此过滤带屏幕位的事件。</summary>
        public string? TenantId { get; }

        internal Subscription(EventHub hub, string? tenantId) { _hub = hub; TenantId = tenantId; }

        /// <summary>投一条事件(在 hub 锁内调用)。积压超上限丢最旧并置 reset 标记。</summary>
        internal void Offer(PipelineEvent ev)
        {
            if (_disposed) return;
            if (_pending.Count >= SubQueueCapacity)
            {
                _pending.Dequeue();
                _resetPending = true;
            }
            _pending.Enqueue(ev);
            _signal.Release();
        }

        /// <summary>等有事件(或超时,超时=调用方写心跳)。</summary>
        public Task<bool> WaitAsync(TimeSpan timeout, CancellationToken ct)
            => _signal.WaitAsync(timeout, ct);

        /// <summary>取走并清空 reset 标记(有标记=队列被挤爆过,调用方先写 reset)。</summary>
        public bool TakeResetPending()
        {
            lock (_hub._gate)
            {
                var r = _resetPending;
                _resetPending = false;
                return r;
            }
        }

        /// <summary>
        /// 取走全部积压事件;顺带把多余信号量清零(事件批量取走,许可不残留)。
        /// tasks 事件做相邻合并:同一 屏(ProjectId+CanvasId 位承载 screenId)+同一任务连续多条只留最新一条——
        /// 事件不带 payload,前端收到只是失效重取,合并成一条语义完全等价;
        /// 键必须含屏幕位(ui-split 的 screenId 走 CanvasId 字段),否则不同屏的事件互相吞掉。
        /// 只瘦订阅队列不瘦环形缓冲(seq 补发靠缓冲,必须保连续),重连续传不受影响。
        /// </summary>
        public List<PipelineEvent> Drain()
        {
            lock (_hub._gate)
            {
                var list = new List<PipelineEvent>(_pending.Count);
                foreach (var ev in _pending)
                {
                    if (list.Count > 0)
                    {
                        var prev = list[^1];
                        if (ev.Scope == "tasks" && prev.Scope == "tasks"
                            && ev.ProjectId == prev.ProjectId && ev.CanvasId == prev.CanvasId && ev.TaskId == prev.TaskId)
                        {
                            list[^1] = ev; // 相邻同项目 tasks 事件:丢弃旧的,保留新 seq
                            continue;
                        }
                    }
                    list.Add(ev);
                }
                _pending.Clear();
                while (_signal.CurrentCount > 0) _signal.Wait(0);
                return list;
            }
        }

        public void Dispose()
        {
            lock (_hub._gate)
            {
                _disposed = true;
                _hub._subs.Remove(this);
            }
        }
    }
}
