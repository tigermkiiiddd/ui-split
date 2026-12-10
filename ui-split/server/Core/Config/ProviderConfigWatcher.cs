using System;
using System.IO;
using System.Threading;

namespace SpritePipeline.Core.Config;

/// <summary>
/// providers.json / user_prefs.json / .env 的文件变更监听：手改文件即生效，不需要重启后端。
///
/// 为什么要有它：这几个文件是**当界面用的**——用户经常直接改。原来只在进程启动时读一次，
/// 手改完不重启则毫无效果、且不报任何错（旧配置继续跑），是个"改了半天没反应"的坑。
/// 现在：文件一变就重读并换进运行态，跟设置页保存走同一条应用路径。
///
/// 只负责"何时该重读"（监听 + 防抖），具体重读动作由调用方给（reload 委托）——
/// 它知道 ProviderRegistry（免鉴权纠偏）和 EventHub（通知前端）在哪。
/// </summary>
public sealed class ProviderConfigWatcher : IDisposable
{
    /// <summary>防抖窗口：编辑器保存常是多步写（截断 → 写 → 改名），窗口内只重载一次。</summary>
    static readonly TimeSpan DebounceDelay = TimeSpan.FromMilliseconds(300);

    readonly Action _reload;
    readonly Action<string>? _onError;
    readonly Timer _debounce;
    readonly object _gate = new();
    readonly System.Collections.Generic.List<FileSystemWatcher> _watchers = new();
    bool _disposed;

    /// <param name="paths">要盯的文件（绝对路径）。任一变更都触发同一个 reload 委托——重读是整份幂等的。</param>
    public ProviderConfigWatcher(System.Collections.Generic.IEnumerable<string> paths, Action reload, Action<string>? onError = null)
    {
        _reload = reload ?? throw new ArgumentNullException(nameof(reload));
        _onError = onError;
        _debounce = new Timer(_ => Fire(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        foreach (var path in paths)
        {
            if (string.IsNullOrEmpty(path)) continue;
            var w = WatchFile(Path.GetDirectoryName(path), Path.GetFileName(path));
            if (w != null) _watchers.Add(w);
        }
    }

    /// <summary>是否真的挂上了监听（一个文件都没挂上时为 false，调用方据此说明"本次没监听上"）。</summary>
    public bool Watching => _watchers.Count > 0;

    FileSystemWatcher? WatchFile(string? dir, string fileName)
    {
        if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(fileName) || !Directory.Exists(dir))
            return null;
        try
        {
            var w = new FileSystemWatcher(dir, fileName)
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.CreationTime,
            };
            // 写入方（编辑器保存、SaveProviders 的 tmp+move、SaveEnvKey 的重写、偏好保存的 tmp+move）都算变更；
            // 重命名也收：tmp → 目标文件的原子替换走的是 Renamed。
            w.Changed += (_, _) => Schedule();
            w.Created += (_, _) => Schedule();
            w.Deleted += (_, _) => Schedule();
            w.Renamed += (_, _) => Schedule();
            // 监听缓冲溢出等：可能已经漏了变更，直接重读一次最稳（重读是幂等的）。
            w.Error += (_, e) => { _onError?.Invoke(e.GetException().Message); Schedule(); };
            w.EnableRaisingEvents = true;
            return w;
        }
        catch (Exception ex)
        {
            // 目录权限/句柄问题不该拖垮后端：退化成"没有热重载"，但必须说出来。
            _onError?.Invoke($"挂载监听失败({dir}\\{fileName}): {ex.Message}");
            return null;
        }
    }

    /// <summary>把重读推迟到防抖窗口之后；窗口内再来事件就顺延。</summary>
    void Schedule()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _debounce.Change(DebounceDelay, Timeout.InfiniteTimeSpan);
        }
    }

    void Fire()
    {
        lock (_gate)
        {
            if (_disposed) return;
        }
        try
        {
            _reload();
        }
        catch (Exception ex)
        {
            // 重载本身炸了也不能让定时器线程掀掉进程：记下来，旧配置继续用。
            _onError?.Invoke($"重载异常: {ex.Message}");
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        foreach (var w in _watchers) w.Dispose();
        _debounce.Dispose();
    }
}
