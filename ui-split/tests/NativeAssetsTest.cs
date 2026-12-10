using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Xunit;

namespace UiSplitServer.Tests;

/// <summary>
/// 锁住「Linux 镜像带 SkiaSharp 原生库」：测试在 Windows 跑，原生库恒在，抓不到 Linux 漏打包——
/// 所以这里直接查项目文件：必须引用 SkiaSharp.NativeAssets.Linux，且版本与 SkiaSharp 主包一致
/// （版本不一致 = 原生库与托管层不匹配，运行时同样炸）。2026-11-29 云端缺 libSkiaSharp.so 回归。
/// </summary>
public class NativeAssetsTest
{
    // 按本测试源文件定位（测试 DLL 可能被运行器影子拷贝到临时目录，从 BaseDirectory 往上找不到仓库）。
    static string ServerCsproj([CallerFilePath] string self = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(self)!, "..", "server", "UiSplitServer.csproj"));

    [Fact]
    public void ServerReferencesLinuxSkiaNativeAssets_WithSameVersion()
    {
        var refs = XDocument.Load(ServerCsproj()).Descendants("PackageReference")
            .ToDictionary(e => (string)e.Attribute("Include")!, e => (string?)e.Attribute("Version"));
        Assert.True(refs.ContainsKey("SkiaSharp.NativeAssets.Linux"),
            "UiSplitServer.csproj 缺 SkiaSharp.NativeAssets.Linux：容器里没有 libSkiaSharp.so，一切绘图会挂");
        Assert.Equal(refs["SkiaSharp"], refs["SkiaSharp.NativeAssets.Linux"]);
    }

    [Fact]
    public void SelfTest_PassesOnDevMachine() => Assert.Equal(0, NativeSelfTest.Run());
}
