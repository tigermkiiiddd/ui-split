using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using SpritePipeline.Core.Config;
using SpritePipeline.Core.Providers;
using SpritePipeline.Core.UiSplit;
using Xunit;

namespace UiSplitServer.Tests;

/// <summary>
/// ComfyUiImageTaskProvider 与自建 Qwen-Image-2.1 工作流 JSON 端到端契约测试（HttpMessageHandler 桩）：
/// 1) 模板加载、零第三方黑盒裁剪节点（GH_CropRestore / GH_MaskCropV2 / Goohai 等）、LoRA 与节点连线校验；
/// 2) remove_split 双链提交（上传源图+遮罩、参数注入）→ 轮询 Running/Error/Succeeded → 双图下载 + CropRect/RemoveCropRect 解析；
/// 3) editor_inpaint 单链提交与轮询（单产物 + CropRect == RemoveCropRect）；
/// 4) splitChannel="local" 解析到 comfyui，切回 "cloud" 解析到 modelscope（互不干扰）。
/// </summary>
public class ComfyUiImageTaskProviderTest
{
    static string UiSplitRoot([CallerFilePath] string file = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, ".."));

    static string RepoRoot([CallerFilePath] string file = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, "..", ".."));

    static readonly Provider ComfyProvider = new()
    {
        ProviderId = "comfyui",
        DisplayName = "本地 ComfyUI",
        BaseUrl = "http://127.0.0.1:8188",
        KeyEnvVar = "",
    };

    static readonly ProviderModel RemoveSplitModel = new()
    {
        Id = "comfyui-qwen21-remove-split",
        Type = "image",
        Adapter = "comfyui_image",
    };

    static readonly ProviderModel InpaintModel = new()
    {
        Id = "comfyui-qwen21-inpaint",
        Type = "image",
        Adapter = "comfyui_image",
    };

    sealed class RecordingHandler : HttpMessageHandler
    {
        public readonly List<(HttpMethod Method, string PathAndQuery, string Body)> Calls = new();
        public Func<HttpRequestMessage, string, HttpResponseMessage> Responder =
            (_, _) => Json(HttpStatusCode.NotFound, """{"error":"unhandled"}""");

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
            Calls.Add((request.Method, request.RequestUri!.PathAndQuery, body));
            return Responder(request, body);
        }

        internal static HttpResponseMessage Json(HttpStatusCode code, string json) => new(code)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

        internal static HttpResponseMessage Png(byte[] bytes) => new(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(bytes),
        };
    }

    // ── 1. 工作流模板校验：零第三方孤海裁剪黑盒节点 ──

    [Theory]
    [InlineData("comfyui-qwen21-remove-split", true)]
    [InlineData("comfyui-qwen21-inpaint", false)]
    public void WorkflowTemplates_LoadCleanly_AndContainZeroThirdPartyBlackboxNodes(string modelId, bool expectDual)
    {
        var path = Path.Combine(UiSplitRoot(), "config", "comfyui_workflows", modelId + ".json");
        Assert.True(File.Exists(path), $"工作流模板缺失: {path}");

        var wf = ComfyUiShared.LoadWorkflowTemplate(path);
        var classTypes = wf
            .Select(kv => kv.Value?["class_type"]?.GetValue<string>() ?? "")
            .ToList();

        string[] forbiddenSubstrings =
        {
            "GH_CropRestore",
            "GH_MaskCrop",
            "GulfSea",
            "孤海",
            "LayerUtility",
            "easy ifElse",
            "Goohai",
            "LoadImageGoohai",
            "DF_Text_Box",
            "Get Image Size",
            "rgthree",
        };
        foreach (var cls in classTypes)
        {
            foreach (var bad in forbiddenSubstrings)
                Assert.DoesNotContain(bad, cls, StringComparison.OrdinalIgnoreCase);
        }

        // 必要节点与最新 LoRA 校验
        Assert.NotNull(ComfyUiImageTaskProvider.FindNode(wf, "LoadImage", "source_image"));
        Assert.NotNull(ComfyUiImageTaskProvider.FindNode(wf, "LoadImage", "mask_image"));
        Assert.NotNull(ComfyUiImageTaskProvider.FindNode(wf, "SpriteSplitPrepare", "remove_prepare"));
        Assert.NotNull(ComfyUiImageTaskProvider.FindNode(wf, "TextEncodeQwenImage21", "remove_prompt"));
        Assert.NotNull(ComfyUiImageTaskProvider.FindNode(wf, "SpriteSplitFinishRemove", "remove_finish"));
        Assert.NotNull(ComfyUiImageTaskProvider.FindNode(wf, "SaveImage", "save_remove"));

        var removePrepare = ComfyUiImageTaskProvider.FindNode(wf, "SpriteSplitPrepare", "remove_prepare")!.Value.Value;
        Assert.True(removePrepare["inputs"]!["dye_green"]!.GetValue<bool>());

        var removeLora = ComfyUiImageTaskProvider.FindNode(wf, "LoraLoaderModelOnly", "remove_lora")!.Value.Value;
        Assert.Equal(@"qwenimage2.1\qwen21_remove_v2_s1500.safetensors", removeLora["inputs"]!["lora_name"]!.GetValue<string>());

        var restoreMask = ComfyUiShared.ReadCropRestoreMask(wf);
        Assert.NotNull(restoreMask);
        Assert.Equal(4.0, restoreMask!.ExpandPct);
        Assert.Equal(5.0, restoreMask.FeatherPct);

        if (expectDual)
        {
            var cutoutPrepare = ComfyUiImageTaskProvider.FindNode(wf, "SpriteSplitPrepare", "cutout_prepare")!.Value.Value;
            Assert.False(cutoutPrepare["inputs"]!["dye_green"]!.GetValue<bool>());
            Assert.NotNull(ComfyUiImageTaskProvider.FindNode(wf, "TextEncodeQwenImage21", "cutout_prompt"));
            Assert.NotNull(ComfyUiImageTaskProvider.FindNode(wf, "SpriteSplitFinishCutout", "cutout_finish"));
            Assert.NotNull(ComfyUiImageTaskProvider.FindNode(wf, "SaveImage", "save_cutout"));

            var cutoutLora = ComfyUiImageTaskProvider.FindNode(wf, "LoraLoaderModelOnly", "cutout_lora")!.Value.Value;
            Assert.Equal(@"qwenimage2.1\qwen21_extract_v9_s1000.safetensors", cutoutLora["inputs"]!["lora_name"]!.GetValue<string>());
        }
        else
        {
            Assert.Null(ComfyUiImageTaskProvider.FindNode(wf, "SpriteSplitPrepare", "cutout_prepare"));
            Assert.Null(ComfyUiImageTaskProvider.FindNode(wf, "SpriteSplitFinishCutout", "cutout_finish"));
            Assert.Null(ComfyUiImageTaskProvider.FindNode(wf, "SaveImage", "save_cutout"));
        }
    }

    // ── 2. remove_split 双链：上传 → 参数注入 → 轮询（Running/Error/Succeeded）→ 下载 + 双裁剪框 ──

    [Fact]
    public async Task RemoveSplit_DualChain_EndToEnd_UploadInjectPollDownload()
    {
        var uploadCount = 0;
        JsonObject? submittedPrompt = null;
        var pollStep = 0;
        var fakeBgBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x01, 0x02 };
        var fakeCutoutBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x09, 0x08 };

        var handler = new RecordingHandler
        {
            Responder = (req, body) =>
            {
                var pq = req.RequestUri!.PathAndQuery;
                if (req.Method == HttpMethod.Post && pq == "/upload/image")
                {
                    uploadCount++;
                    Assert.Contains("name=type", body);
                    Assert.Contains("input", body);
                    Assert.Contains("name=overwrite", body);
                    Assert.Contains("true", body);
                    var uploadedName = uploadCount == 1 ? "uploaded_src.png" : "uploaded_mask.png";
                    return RecordingHandler.Json(HttpStatusCode.OK,
                        $$"""{"name":"{{uploadedName}}","subfolder":"","type":"input"}""");
                }
                if (req.Method == HttpMethod.Post && pq == "/prompt")
                {
                    submittedPrompt = JsonNode.Parse(body)!["prompt"]!.AsObject();
                    return RecordingHandler.Json(HttpStatusCode.OK, """{"prompt_id":"pid-dual-001"}""");
                }
                if (req.Method == HttpMethod.Get && pq == "/history/pid-dual-001")
                {
                    pollStep++;
                    if (pollStep == 1)
                        return RecordingHandler.Json(HttpStatusCode.OK, "{}");
                    return RecordingHandler.Json(HttpStatusCode.OK, """
                        {
                          "pid-dual-001": {
                            "status": { "status_str": "success", "completed": true },
                            "outputs": {
                              "save_remove": {
                                "images": [{ "filename": "bg_0001.png", "subfolder": "split", "type": "output" }]
                              },
                              "save_cutout": {
                                "images": [{ "filename": "cut_0001.png", "subfolder": "split", "type": "output" }]
                              },
                              "remove_finish": {
                                "crop_rect": [10, 20, 200, 150]
                              },
                              "cutout_finish": {
                                "crop_rect": [15, 25, 180, 140]
                              }
                            }
                          }
                        }
                        """);
                }
                if (req.Method == HttpMethod.Get && pq.StartsWith("/view?", StringComparison.Ordinal))
                {
                    if (pq.Contains("filename=bg_0001.png")) return RecordingHandler.Png(fakeBgBytes);
                    if (pq.Contains("filename=cut_0001.png")) return RecordingHandler.Png(fakeCutoutBytes);
                }
                return RecordingHandler.Json(HttpStatusCode.NotFound, """{"error":"unexpected"}""");
            },
        };

        // 传入大仓库根也能自动对齐到 ui-split/config/comfyui_workflows/
        var provider = new ComfyUiImageTaskProvider(RepoRoot(), handler);
        Assert.Equal("comfyui_image", provider.Adapter);
        Assert.IsAssignableFrom<IKeylessProvider>(provider);

        var request = new ImageTaskRequest
        {
            Prompt = "", // 空提示词应自动填 ComfyUiShared.RemovePromptDefault
            CutoutPrompt = "金色钻石图标",
            Refs = new[] { new byte[] { 1, 2, 3, 4 } },
            Mask = new byte[] { 5, 6, 7, 8 },
            Model = RemoveSplitModel.Id,
            Seed = 123456,
            Steps = 6,
            RemoveCropExpand = 1.5,
            CutoutCropExpand = 1.25,
            ColorRestore = 0.85,
            CutoutColorRestore = 0.2,
            MaskFill = false,
            MaxSampleEdge = 1536,
        };

        var promptId = await provider.SubmitAsync(request, ComfyProvider, RemoveSplitModel, new ProviderSecret("comfyui", ""), default);
        Assert.Equal("pid-dual-001", promptId);
        Assert.Equal(2, uploadCount);
        Assert.NotNull(submittedPrompt);

        // 验证参数注入
        Assert.Equal("uploaded_src.png", submittedPrompt!["source_image"]!["inputs"]!["image"]!.GetValue<string>());
        Assert.Equal("uploaded_mask.png", submittedPrompt["mask_image"]!["inputs"]!["image"]!.GetValue<string>());
        Assert.Equal(ComfyUiShared.RemovePromptDefault, submittedPrompt["remove_prompt"]!["inputs"]!["prompt"]!.GetValue<string>());
        Assert.Equal("金色钻石图标", submittedPrompt["cutout_prompt"]!["inputs"]!["prompt"]!.GetValue<string>());
        Assert.Equal(123456, submittedPrompt["random_noise"]!["inputs"]!["noise_seed"]!.GetValue<int>());

        var sigmas = submittedPrompt["manual_sigmas"]!["inputs"]!["sigmas"]!.GetValue<string>()
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(7, sigmas.Length); // 6 步 = 7 个 sigma 点

        Assert.Equal(1.5, submittedPrompt["remove_prepare"]!["inputs"]!["crop_expand"]!.GetValue<double>());
        Assert.False(submittedPrompt["remove_prepare"]!["inputs"]!["mask_fill"]!.GetValue<bool>());
        Assert.Equal(1536, submittedPrompt["remove_prepare"]!["inputs"]!["max_sample_edge"]!.GetValue<int>());

        Assert.Equal(1.25, submittedPrompt["cutout_prepare"]!["inputs"]!["crop_expand"]!.GetValue<double>());
        Assert.False(submittedPrompt["cutout_prepare"]!["inputs"]!["mask_fill"]!.GetValue<bool>());
        Assert.Equal(1536, submittedPrompt["cutout_prepare"]!["inputs"]!["max_sample_edge"]!.GetValue<int>());

        Assert.Equal(0.85, submittedPrompt["remove_finish"]!["inputs"]!["color_restore"]!.GetValue<double>());
        Assert.Equal(0.2, submittedPrompt["cutout_finish"]!["inputs"]!["color_restore"]!.GetValue<double>());

        // 轮询 1：未完成 → Running
        var p1 = await provider.PollAsync(promptId, ComfyProvider, RemoveSplitModel, new ProviderSecret("comfyui", ""), default);
        Assert.Equal(VideoPollStatus.Running, p1.Status);

        // 轮询 2：完成 → 下载双产物 + 精确 CropRect / RemoveCropRect
        var p2 = await provider.PollAsync(promptId, ComfyProvider, RemoveSplitModel, new ProviderSecret("comfyui", ""), default);
        Assert.Equal(VideoPollStatus.Succeeded, p2.Status);
        Assert.Equal("png", p2.OutputExt);
        Assert.Equal((10, 20, 200, 150), p2.RemoveCropRect);
        Assert.Equal((15, 25, 180, 140), p2.CropRect);
        Assert.NotNull(p2.DownloadImages);

        var images = await p2.DownloadImages!(default, null);
        Assert.Equal(2, images.Length);
        Assert.Equal(fakeBgBytes, images[0]);
        Assert.Equal(fakeCutoutBytes, images[1]);
    }

    [Fact]
    public async Task Poll_ErrorStatus_ReturnsFailedWithDetail()
    {
        var handler = new RecordingHandler
        {
            Responder = (_, _) => RecordingHandler.Json(HttpStatusCode.OK, """
                {
                  "pid-err": {
                    "status": {
                      "status_str": "error",
                      "completed": false,
                      "messages": [
                        ["execution_error", {
                          "node_id": "remove_prepare",
                          "node_type": "SpriteSplitPrepare",
                          "exception_message": "mask 为空，无法裁剪"
                        }]
                      ]
                    },
                    "outputs": {}
                  }
                }
                """),
        };

        var provider = new ComfyUiImageTaskProvider(UiSplitRoot(), handler);
        var poll = await provider.PollAsync("pid-err", ComfyProvider, RemoveSplitModel, new ProviderSecret("comfyui", ""), default);
        Assert.Equal(VideoPollStatus.Failed, poll.Status);
        Assert.Contains("SpriteSplitPrepare", poll.Error);
        Assert.Contains("mask 为空，无法裁剪", poll.Error);
    }

    // ── 3. editor_inpaint 单链提交与轮询 ──

    [Fact]
    public async Task EditorInpaint_SingleChain_EndToEnd()
    {
        JsonObject? submittedPrompt = null;
        var fakeEditedBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x42, 0x43 };
        var uploadIdx = 0;

        var handler = new RecordingHandler
        {
            Responder = (req, body) =>
            {
                var pq = req.RequestUri!.PathAndQuery;
                if (req.Method == HttpMethod.Post && pq == "/upload/image")
                {
                    uploadIdx++;
                    return RecordingHandler.Json(HttpStatusCode.OK,
                        $$"""{"name":"inpaint_{{uploadIdx}}.png","subfolder":"","type":"input"}""");
                }
                if (req.Method == HttpMethod.Post && pq == "/prompt")
                {
                    submittedPrompt = JsonNode.Parse(body)!["prompt"]!.AsObject();
                    return RecordingHandler.Json(HttpStatusCode.OK, """{"prompt_id":"pid-inpaint-001"}""");
                }
                if (req.Method == HttpMethod.Get && pq == "/history/pid-inpaint-001")
                {
                    return RecordingHandler.Json(HttpStatusCode.OK, """
                        {
                          "pid-inpaint-001": {
                            "status": { "status_str": "success", "completed": true },
                            "outputs": {
                              "save_remove": {
                                "images": [{ "filename": "edited_0001.png", "subfolder": "", "type": "output" }]
                              },
                              "remove_finish": {
                                "crop_rect": [30, 40, 120, 90]
                              }
                            }
                          }
                        }
                        """);
                }
                if (req.Method == HttpMethod.Get && pq.Contains("filename=edited_0001.png"))
                    return RecordingHandler.Png(fakeEditedBytes);

                return RecordingHandler.Json(HttpStatusCode.NotFound, """{"error":"unexpected"}""");
            },
        };

        var provider = new ComfyUiImageTaskProvider(UiSplitRoot(), handler);
        var reqObj = new ImageTaskRequest
        {
            Prompt = "将绿色区域替换为深蓝木纹背景",
            Refs = new[] { new byte[] { 10, 20, 30 } },
            Mask = new byte[] { 40, 50, 60 },
            Model = InpaintModel.Id,
            Seed = 777,
            Steps = 9,
            RemoveCropExpand = 1.3,
            ColorRestore = 0.9,
            MaskFill = true,
            MaxSampleEdge = 2048,
        };

        var promptId = await provider.SubmitAsync(reqObj, ComfyProvider, InpaintModel, new ProviderSecret("comfyui", ""), default);
        Assert.Equal("pid-inpaint-001", promptId);
        Assert.NotNull(submittedPrompt);
        Assert.Equal("将绿色区域替换为深蓝木纹背景", submittedPrompt!["remove_prompt"]!["inputs"]!["prompt"]!.GetValue<string>());
        Assert.Equal(777, submittedPrompt["random_noise"]!["inputs"]!["noise_seed"]!.GetValue<int>());
        Assert.Equal(1.3, submittedPrompt["remove_prepare"]!["inputs"]!["crop_expand"]!.GetValue<double>());
        Assert.Equal(0.9, submittedPrompt["remove_finish"]!["inputs"]!["color_restore"]!.GetValue<double>());

        var poll = await provider.PollAsync(promptId, ComfyProvider, InpaintModel, new ProviderSecret("comfyui", ""), default);
        Assert.Equal(VideoPollStatus.Succeeded, poll.Status);
        Assert.Equal((30, 40, 120, 90), poll.RemoveCropRect);
        Assert.Equal(poll.RemoveCropRect, poll.CropRect); // 单链 CropRect = RemoveCropRect
        var images = await poll.DownloadImages!(default, null);
        Assert.Single(images);
        Assert.Equal(fakeEditedBytes, images[0]);
    }

    // ── 4. 角色解析：本地通道 remove_split / editor_inpaint → comfyui 条目（单源 providers.json） ──

    [Fact]
    public void ProvidersJson_RolesResolveToLocalComfyUi()
    {
        var uiSplitRoot = UiSplitRoot();
        // 直接读入库的 config/providers.json（绕开本机 gitignored 的 providers.local.json 覆盖）。
        var rawJson = File.ReadAllText(ProviderConfigLoader.GetConfigPath(uiSplitRoot));
        var providers = ProviderConfigLoader.ParseProvidersBody(rawJson)!;

        var bundle = new ProviderConfigBundle();
        bundle.Apply(providers, null, new Dictionary<string, string>());

        // remove_split → comfyui-qwen21-remove-split，editor_inpaint → comfyui-qwen21-inpaint
        var (splitProvider, splitModel, splitErr) = bundle.ResolveForTask("remove_split");
        Assert.Null(splitErr);
        Assert.Equal("comfyui", splitProvider!.ProviderId);
        Assert.Equal("comfyui-qwen21-remove-split", splitModel!.Id);
        Assert.Equal("comfyui_image", splitModel.Adapter);

        var (inpaintProvider, inpaintModel, inpaintErr) = bundle.ResolveForTask("editor_inpaint");
        Assert.Null(inpaintErr);
        Assert.Equal("comfyui", inpaintProvider!.ProviderId);
        Assert.Equal("comfyui-qwen21-inpaint", inpaintModel!.Id);
        Assert.Equal("comfyui_image", inpaintModel.Adapter);

        // ReadRemoveSplitCropRestore 能从模板的 SpriteSplitFinishRemove 读出 (4, 5)
        var restore = UiSplitService.ReadRemoveSplitCropRestore(uiSplitRoot, bundle);
        Assert.Equal(4.0, restore.ExpandPct);
        Assert.Equal(5.0, restore.FeatherPct);
    }
}
