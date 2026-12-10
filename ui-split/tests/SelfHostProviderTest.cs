using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SpritePipeline.Core.Config;
using SpritePipeline.Core.Providers;
using Xunit;

namespace UiSplitServer.Tests;

/// <summary>
/// SelfHostedImageTaskProvider 契约测试（HttpMessageHandler 桩，无真实网络/GPU）：
/// 提交体形状（base64 双图 + 提示词 + 采样参数）、taskId 提取、轮询三态映射
/// （running→Pending / succeeded→OkMany 双产物+CropRect / failed→Fail）、
/// 404→失败终态（服务重启丢履历）、X-Api-Key 可选鉴权、输入校验（恰 1 图 + 必须有 mask）。
/// </summary>
public class SelfHostProviderTest
{
    static readonly Provider Provider = new()
    {
        ProviderId = "selfhost",
        BaseUrl = "http://127.0.0.1:7861",
        KeyEnvVar = "",
    };

    static readonly ProviderModel Model = new()
    {
        Id = "selfhost-remove-split",
        Type = "image",
        Adapter = "selfhost_image",
    };

    static ImageTaskRequest Request(byte[]? mask = null) => new()
    {
        Prompt = "",
        CutoutPrompt = "抠出图标",
        Refs = new[] { new byte[] { 1, 2, 3 } },
        Mask = mask ?? new byte[] { 8, 8, 8 },
        Model = "selfhost-remove-split",
        Seed = 42,
        Steps = 9,
        RemoveCropExpand = 1.4,
        CutoutCropExpand = 1.3,
        ColorRestore = 1.0,
        MaskFill = true,
        MaxSampleEdge = 2048,
    };

    sealed class StubHandler : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest;
        public string? LastBody;
        public Func<HttpRequestMessage, string, HttpResponseMessage> Responder =
            (_, _) => Json(HttpStatusCode.OK, """{"taskId":"t-123"}""");

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            LastRequest = request;
            LastBody = request.Content == null ? "" : request.Content.ReadAsStringAsync(ct).Result;
            return Task.FromResult(Responder(request, LastBody));
        }

        internal static HttpResponseMessage Json(HttpStatusCode code, string body) => new(code)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
    }

    static SelfHostedImageTaskProvider NewProvider(StubHandler handler)
    {
        // internal 构造（handler 注入口）与 FalImageTaskProvider 同模式。
        var ctor = typeof(SelfHostedImageTaskProvider).GetConstructor(
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
            null, new[] { typeof(HttpMessageHandler) }, null);
        return (SelfHostedImageTaskProvider)ctor!.Invoke(new object[] { handler });
    }

    // ── 提交 ──

    [Fact]
    public async Task SubmitPostsJsonContractAndReturnsTaskId()
    {
        var handler = new StubHandler();
        var provider = NewProvider(handler);

        var taskId = await provider.SubmitAsync(Request(), Provider, Model, new ProviderSecret("selfhost", "k"), default);

        Assert.Equal("t-123", taskId);
        Assert.EndsWith("/remove_split", handler.LastRequest!.RequestUri!.ToString());
        using var doc = JsonDocument.Parse(handler.LastBody!);
        var root = doc.RootElement;
        Assert.Equal("data:image/png;base64,AQID", root.GetProperty("image").GetString());
        Assert.Equal("data:image/png;base64,CAgI", root.GetProperty("mask").GetString());
        Assert.Equal("", root.GetProperty("removePrompt").GetString());
        Assert.Equal("抠出图标", root.GetProperty("cutoutPrompt").GetString());
        Assert.Equal(42, root.GetProperty("seed").GetInt32());
        Assert.Equal(9, root.GetProperty("steps").GetInt32());
        Assert.Equal(1.4, root.GetProperty("removeCropExpand").GetDouble());
        Assert.Equal(1.3, root.GetProperty("cutoutCropExpand").GetDouble());
        Assert.Equal(1.0, root.GetProperty("colorRestore").GetDouble());
        Assert.True(root.GetProperty("maskFill").GetBoolean());
        Assert.Equal(2048, root.GetProperty("maxSampleEdge").GetInt32());
    }

    [Fact]
    public async Task SubmitWithoutRefsOrMaskIsRejected()
    {
        var provider = NewProvider(new StubHandler());
        var noRefs = Request();
        noRefs.Refs = Array.Empty<byte[]>();
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => provider.SubmitAsync(noRefs, Provider, Model, null, default));
        var noMask = Request(mask: null);
        noMask.Mask = null;
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => provider.SubmitAsync(noMask, Provider, Model, null, default));
    }

    // ── 轮询 ──

    [Fact]
    public async Task PollRunningMapsToPending()
    {
        var handler = new StubHandler
        {
            Responder = (_, _) => StubHandler.Json(HttpStatusCode.OK, """{"status":"running"}"""),
        };
        var result = await NewProvider(handler).PollAsync("t-1", Provider, Model, null, default);
        Assert.Equal(VideoPollStatus.Running, result.Status);
        Assert.EndsWith("/task/t-1", handler.LastRequest!.RequestUri!.ToString());
    }

    [Fact]
    public async Task PollSucceededMapsDualImagesAndCropRect()
    {
        const string bg = "data:image/png;base64,Ymcfdg==";
        const string cut = "data:image/png;base64,Y3V0b3V0";
        // 拼接而非原始内插字符串：载荷尾部 "h":103}} 的连续右括号会撞 CS9007（$ 数量不够当内容）。
        var payload = "{\"status\":\"succeeded\",\"backgroundPng\":\"" + bg + "\",\"cutoutPng\":\"" + cut +
                      "\",\"cropRect\":{\"x\":6,\"y\":7,\"w\":158,\"h\":103}}";
        var handler = new StubHandler
        {
            Responder = (_, _) => StubHandler.Json(HttpStatusCode.OK, payload),
        };
        var result = await NewProvider(handler).PollAsync("t-2", Provider, Model, null, default);

        Assert.Equal(VideoPollStatus.Succeeded, result.Status);
        Assert.Equal("png", result.OutputExt);
        Assert.NotNull(result.DownloadImages);
        Assert.Equal((6, 7, 158, 103), result.CropRect);
        var images = await result.DownloadImages!(default, null);
        Assert.Equal(2, images.Length);
        // 顺序=variant 顺序：0 背景、1 抠图
        Assert.Equal(Convert.FromBase64String("Ymcfdg=="), images[0]);
        Assert.Equal(Convert.FromBase64String("Y3V0b3V0"), images[1]);
    }

    [Fact]
    public async Task PollFailedMapsToFailWithError()
    {
        var handler = new StubHandler
        {
            Responder = (_, _) => StubHandler.Json(HttpStatusCode.OK,
                """{"status":"failed","error":"mask 尺寸与原图不一致"}"""),
        };
        var result = await NewProvider(handler).PollAsync("t-3", Provider, Model, null, default);
        Assert.Equal(VideoPollStatus.Failed, result.Status);
        Assert.Contains("mask 尺寸与原图不一致", result.Error);
    }

    [Fact]
    public async Task PollUnknownTaskIsFailNotThrow()
    {
        var handler = new StubHandler
        {
            Responder = (_, _) => StubHandler.Json(HttpStatusCode.NotFound, """{"detail":"任务不存在"}"""),
        };
        var result = await NewProvider(handler).PollAsync("gone", Provider, Model, null, default);
        Assert.Equal(VideoPollStatus.Failed, result.Status);
        Assert.Contains("不存在", result.Error);
    }

    // ── 鉴权 ──

    [Fact]
    public async Task ApiKeyHeaderOnlyWhenSecretPresent()
    {
        var handler = new StubHandler();
        var provider = NewProvider(handler);
        await provider.SubmitAsync(Request(), Provider, Model, new ProviderSecret("selfhost", "sk-123"), default);
        Assert.Equal("sk-123", string.Join(",", handler.LastRequest!.Headers.GetValues("X-Api-Key")));

        handler.LastRequest = null;
        await provider.SubmitAsync(Request(), Provider, Model, null, default);
        Assert.False(handler.LastRequest!.Headers.Contains("X-Api-Key"));
    }

    [Fact]
    public async Task ServerErrorSurfacesDetail()
    {
        var handler = new StubHandler
        {
            Responder = (_, _) => StubHandler.Json(HttpStatusCode.ServiceUnavailable,
                """{"detail":"推理管线未就绪"}"""),
        };
        var provider = NewProvider(handler);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => provider.SubmitAsync(Request(), Provider, Model, null, default));
        Assert.Contains("推理管线未就绪", ex.Message);
    }
}
