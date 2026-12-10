using System;
using System.IO;

namespace SpritePipeline.Core.Gen;

/// <summary>
/// 一份资产在界面文件夹里的归类（沿用老仓库「一个画布一个文件夹」的定稿：一个 screen 一个文件夹，中间文件收进子文件夹）。
/// </summary>
public enum AssetKind
{
    /// <summary>成品：生成结果、保存的图、上传 / 粘贴 / 派生的素材。直接放在界面文件夹里。</summary>
    Output,
    /// <summary>图层位图与蒙版（拆 UI 落层产物）。放进「_图层」。</summary>
    Layer,
    /// <summary>序列帧的某一帧。放进「_帧」。</summary>
    Frame,
}

/// <summary>
/// 资产物理路径的形状判据（唯一实现）。现行布局——一个 screen 一个文件夹：
/// <code>
/// &lt;media&gt;/&lt;screen前缀&gt;/&lt;screen前缀&gt;_&lt;序号&gt;.&lt;ext&gt;          成品
/// &lt;media&gt;/&lt;screen前缀&gt;/_图层/&lt;screen前缀&gt;_&lt;序号&gt;.&lt;ext&gt;    图层位图、蒙版
/// &lt;media&gt;/&lt;screen前缀&gt;/_帧/&lt;screen前缀&gt;_&lt;序号&gt;.&lt;ext&gt;      序列帧
/// </code>
/// media 只有 images（ui-split 不产音视频）。rel_path 相对资产根
/// （&lt;uiSplitRoot&gt;/.gen/assets——老仓库相对项目根且带 assets 首段，这里根即资产根，首段并入）。
/// </summary>
public static class AssetPaths
{
    /// <summary>图层位图与蒙版的子文件夹名。</summary>
    public const string LayerFolder = "_图层";
    /// <summary>序列帧的子文件夹名。</summary>
    public const string FrameFolder = "_帧";

    /// <summary>路径分隔统一为正斜杠（rel_path 落库前的比较口径）。</summary>
    public static string Normalize(string path) => path.Replace('\\', '/');

    /// <summary>现行布局下的资产根相对路径。</summary>
    public static string ScreenRelPath(string media, string prefix, long sequence, string ext, AssetKind kind)
    {
        var file = $"{prefix}_{sequence:D4}.{ext}";
        var sub = SubfolderOf(kind);
        return sub == null
            ? Path.Combine(media, prefix, file)
            : Path.Combine(media, prefix, sub, file);
    }

    static string? SubfolderOf(AssetKind kind) => kind switch
    {
        AssetKind.Layer => LayerFolder,
        AssetKind.Frame => FrameFolder,
        _ => null,
    };
}
