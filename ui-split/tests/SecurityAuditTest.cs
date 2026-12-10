using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using SpritePipeline.Core.Config;
using SpritePipeline.Core.Providers;
using SpritePipeline.Core.Server;
using SpritePipeline.Core.UiSplit;
using UiSplitServer.Db;
using Xunit;

namespace UiSplitServer.Tests;

/// <summary>
/// 安全审计回归（本地单用户版保留项）：
/// - admin 写路由一律 403（写入口根本不该存在——本机被同网段/内网穿透访问同样能改到）；
/// - user-prefs 存内存覆盖层、不写全局 user_prefs.json；
/// - 字体名白名单拒 <c>../</c> 与路径分隔符，正常名照常能读；
/// - 生成凭据唯一入口 SecretFor：.env 取值、免鉴权 provider 恒 null。
/// （原多租户隔离/登录门/访客凭据用例已随登录拆除一起退役。）
/// 与其它 agent 用例同一串行集合（UiSplitRuntime 是进程级）。
/// </summary>
[Collection("ui-split-agent-serial")]
public class SecurityAuditTest
{
    static string TempDir() => AgentRunTest.TempDir();

    static JsonElement JsonOf(ApiResponse res) => AgentRunTest.JsonOf(res);

    /// <summary>带一个文本 + 一个图像模型的最小 app（group 与 AgentRunTest.BuildApp 同形）。</summary>
    static StudioApp BuildApp(string dir)
    {
        var (app, _) = AgentRunTest.BuildApp(dir);
        return app;
    }

    // ─────────── admin 写路由（本地单用户版）：坏报文明确拒绝、不落半个文件 ───────────

    [Fact]
    public async Task AdminWrites_RejectBadPayloads_NoHalfFiles()
    {
        var dir = TempDir();
        try
        {
            var app = BuildApp(dir);
            Directory.CreateDirectory(Path.Combine(dir, "config"));

            // providers 数组缺失/形状不符 → 400，一个字节不落盘。
            Assert.Equal(400, (await AgentRunTest.Send(app.Router, "PUT", "/api/admin/providers", "{}")).Status);
            Assert.Equal(400, (await AgentRunTest.Send(app.Router, "PUT", "/api/admin/providers", "not-json")).Status);
            Assert.False(File.Exists(Path.Combine(dir, "config", "providers.json")));

            // keyName 非法（要进 .env，坏名会让解析错位）→ 400。
            Assert.Equal(400, (await AgentRunTest.Send(app.Router, "PUT", "/api/admin/provider-key",
                JsonSerializer.Serialize(new { keyName = "BAD NAME", keyValue = "x" }))).Status);
            Assert.False(File.Exists(Path.Combine(dir, ".env")));

            // PATCH 不提供（设置页只有全量保存一种写法，§18）：裸 router 直返 null（生产层兜底 404）。
            var patch = await app.Router.DispatchAsync(new ApiRequest
            { Method = "PATCH", Path = "/api/admin/providers", Body = "{}" }, default);
            Assert.Null(patch);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    // ─────────── user-prefs：内存覆盖层 ───────────

    /// <summary>
    /// 覆盖层存内存、绝不写全局 user_prefs.json；清回未指定 = 回落基线。
    /// </summary>
    [Fact]
    public async Task UserPrefs_InMemory_NoGlobalFileWrite()
    {
        var dir = TempDir();
        try
        {
            var app = BuildApp(dir);
            // 再挂一个第二文本模型供选择。
            var provider = app.Config.Providers[0];
            var models = new List<ProviderModel>(provider.Models)
            {
                new() { Id = "qwen-mock-2", DisplayName = "Mock 文本 2", Type = "text", Adapter = "mock_text",
                        Capabilities = new ModelCapabilities { Vision = true } },
            };
            var withTwo = new Provider
            {
                ProviderId = provider.ProviderId,
                DisplayName = provider.DisplayName,
                BaseUrl = provider.BaseUrl,
                KeyEnvVar = provider.KeyEnvVar,
                Models = models.ToArray(),
            };
            app.Config.Apply(new List<Provider> { withTwo },
                new UserDefaults { Text = new TextModelDefault { ProviderId = "mock", ModelId = "qwen-mock" } },
                app.Config.Env);

            var body = JsonSerializer.Serialize(new
            {
                defaults = new { text = new { providerId = "mock", modelId = "qwen-mock-2" } },
            });

            // 写入成功并读回自己的选择。
            var put = await AgentRunTest.Send(app.Router, "PUT", "/api/user-prefs", body);
            Assert.Equal(200, put.Status);
            var read = JsonOf(await AgentRunTest.Send(app.Router, "GET", "/api/user-prefs", null));
            Assert.Equal("qwen-mock-2", read.GetProperty("defaults").GetProperty("text").GetProperty("modelId").GetString());

            // GET /api/providers 的 defaults 也是生效值（设置页首屏数据源）。
            var view = JsonOf(await AgentRunTest.Send(app.Router, "GET", "/api/providers", null));
            Assert.Equal("qwen-mock-2", view.GetProperty("defaults").GetProperty("text").GetProperty("modelId").GetString());

            // 绝不写全局文件（服务器基线的唯一载体，只有运维能手改）。
            Assert.False(File.Exists(UserPrefsStore.GetPath(dir)));

            // 清回未指定 = 回落基线（不是「没有默认」）。
            var clear = await AgentRunTest.Send(app.Router, "PUT", "/api/user-prefs",
                JsonSerializer.Serialize(new { defaults = new { text = (object?)null } }));
            Assert.Equal(200, clear.Status);
            var read2 = JsonOf(await AgentRunTest.Send(app.Router, "GET", "/api/user-prefs", null));
            Assert.Equal("qwen-mock", read2.GetProperty("defaults").GetProperty("text").GetProperty("modelId").GetString());
        }
        finally
        {
            UserPrefsOverlay.ClearForTests();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>坏值不存：指向未知 provider / 非文本模型一律 400，覆盖层不被污染。</summary>
    [Fact]
    public async Task UserPrefs_RejectsInvalidSelection()
    {
        var dir = TempDir();
        try
        {
            var app = BuildApp(dir);

            var unknown = await AgentRunTest.Send(app.Router, "PUT", "/api/user-prefs",
                JsonSerializer.Serialize(new { defaults = new { text = new { providerId = "nope", modelId = "x" } } }));
            Assert.Equal(400, unknown.Status);

            // 图像模型不是文本模型：拒。
            var image = await AgentRunTest.Send(app.Router, "PUT", "/api/user-prefs",
                JsonSerializer.Serialize(new { defaults = new { text = new { providerId = "mock", modelId = "mock-image" } } }));
            Assert.Equal(400, image.Status);

            // 只给一半：拒（不猜）。
            var half = await AgentRunTest.Send(app.Router, "PUT", "/api/user-prefs",
                JsonSerializer.Serialize(new { defaults = new { text = new { providerId = "mock" } } }));
            Assert.Equal(400, half.Status);

            // 覆盖层没被写进任何坏值（仍回落基线）。
            Assert.Null(UserPrefsOverlay.Get());
        }
        finally
        {
            UserPrefsOverlay.ClearForTests();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    // ─────────── 字体名路径探测 ───────────

    [Fact]
    public void FontName_Whitelist_RejectsTraversalAndSeparators()
    {
        foreach (var bad in new[]
                 {
                     "../secret", "..\\secret", "a/b", "a\\b", "..", ".", "a:b", "a*b", "a?b", "a\"b",
                     "a<b", "a>b", "a|b", "\0x", "  ", "",
                 })
            Assert.False(UiSplitService.IsSafeFontName(bad), $"应拒绝: '{bad}'");

        foreach (var good in new[] { "MyBrand", "思源黑体", "Source-Han_Sans", "v1.2", "My Font", "NotoSansSC-Regular" })
            Assert.True(UiSplitService.IsSafeFontName(good), $"应允许: '{good}'");
    }

    /// <summary>
    /// 探测被堵死：fonts 目录外放一个真文件，用 <c>../</c> 名字读它必须拿不到字节；
    /// 正常名照常读到（对照组，证明闸不是把功能砍了）。
    /// </summary>
    [Fact]
    public void ReadUserFont_Traversal_ReturnsNull_NormalNameWorks()
    {
        var root = Path.Combine(Path.GetTempPath(), "font-guard-" + Guid.NewGuid().ToString("N"));
        var fonts = Path.Combine(root, "assets", "fonts");
        Directory.CreateDirectory(fonts);
        try
        {
            // fonts 目录外的秘密文件（相对 fonts 目录是 ../secret.ttf）。
            File.WriteAllBytes(Path.Combine(root, "assets", "secret.ttf"), new byte[] { 1, 2, 3 });
            // fonts 目录内的正常字体。
            File.WriteAllBytes(Path.Combine(fonts, "Brand.ttf"), new byte[] { 9, 9 });

            Assert.Null(UiSplitService.ReadUserFont(root, "../secret"));
            Assert.Null(UiSplitService.ReadUserFont(root, "..\\secret"));
            Assert.Null(UiSplitService.ReadUserFont(root, "../assets/secret"));
            Assert.Null(UiSplitService.ReadUserFont(root, ".."));

            var ok = UiSplitService.ReadUserFont(root, "Brand");
            Assert.NotNull(ok);
            Assert.Equal(new byte[] { 9, 9 }, ok);
            // 带扩展名的精确名同样可用（白名单允许点）。
            Assert.NotNull(UiSplitService.ReadUserFont(root, "Brand.ttf"));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    // ─────────── 生成凭据唯一入口 ───────────

    /// <summary>
    /// <see cref="UiSplitService.SecretFor"/> 是生成类提交的唯一凭据入口（本地单用户版）：
    /// - .env 有值 → 取它（运营者自己的 key）；
    /// - .env 没值 → null（提交方按「缺 API key」如实报错）；
    /// - 免鉴权 provider（keyEnvVar 空）恒 null。
    /// </summary>
    [Fact]
    public void SecretFor_EnvFallback_KeylessNull()
    {
        const string keyEnv = "SPRITE_PIPELINE_KEY_MODELSCOPE";
        var provider = new Provider { ProviderId = "ms", BaseUrl = "http://ms.invalid", KeyEnvVar = keyEnv };
        var cfg = new ProviderConfigBundle();
        cfg.Apply(new List<Provider> { provider }, null,
            new Dictionary<string, string> { [keyEnv] = "operator-env-token" });

        var secret = UiSplitService.SecretFor(provider, cfg);
        Assert.NotNull(secret);
        Assert.Equal("operator-env-token", secret!.ApiKey);

        // .env 没值 = null（不猜不兜底）。
        cfg.Apply(new List<Provider> { provider }, null, new Dictionary<string, string>());
        Assert.Null(UiSplitService.SecretFor(provider, cfg));

        // 免鉴权 provider（keyEnvVar 空）恒 null。
        Assert.Null(UiSplitService.SecretFor(new Provider { ProviderId = "comfy" }, cfg));
    }
}
