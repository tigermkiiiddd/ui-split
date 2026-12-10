using System;
using System.Threading;

namespace SpritePipeline.Core.Config;

/// <summary>
/// 偏好的**内存覆盖层**（本地单用户）：默认文本模型的选择只存内存（进程重启即清，重选即可），
/// 不写 user_prefs.json 基线——那个文件是运营者在服务器上配的基线（ProviderConfigWatcher 监听），
/// 网页写它会改服务器默认并触发热重载。
///
/// 口径：
/// - 读的时候**覆盖层优先，缺省回落基线** <see cref="ProviderConfigBundle.Defaults"/>；
/// - 校验与运行时同一条规则：写入前用 <see cref="ProviderModelResolver.ResolveConfiguredText"/> 验一遍，
///   指向未知 provider / 非文本模型一律拒绝，不存坏值。
///
/// 单源：唯一读写入口就是本类；解析入口仍是 <see cref="ProviderModelResolver.ResolveConfiguredText"/>
/// （这里只提供「生效的 defaults」，不另写一套解析）。
/// </summary>
public static class UserPrefsOverlay
{
    static readonly object Gate = new();
    static UserDefaults? _overlay;

    /// <summary>生效偏好（没设过 = null，交调用方回落基线）。</summary>
    public static UserDefaults? Get()
    {
        lock (Gate) return _overlay;
    }

    /// <summary>
    /// 写默认文本模型（整份覆盖 defaults）。null = 显式「未指定」（清掉覆盖层，回落基线；
    /// 基线也可能为空，那就如实报错要求先选）。
    /// </summary>
    public static void Set(UserDefaults? defaults)
    {
        lock (Gate) _overlay = defaults;
    }

    /// <summary>测试清理（进程级内存，用例之间要互不影响）。</summary>
    public static void ClearForTests() { lock (Gate) _overlay = null; }

    /// <summary>是否设了覆盖（诊断日志用）。</summary>
    public static bool HasOverlay { get { lock (Gate) return _overlay != null; } }
}
