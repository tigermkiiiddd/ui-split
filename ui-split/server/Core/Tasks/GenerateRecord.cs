using System;
using System.Collections.Generic;
using System.Text.Json;
using SpritePipeline.Core.Gen;
using SpritePipeline.Core.Media;

namespace SpritePipeline.Core.Tasks;

/// <summary>
/// 生成履历(无 secret)。Submit 时建草稿,状态迁移时更新并落盘(IStudioStore.SaveTask)——
/// 每一次生成请求都有持久化记录,后端重启可恢复查询。
/// 老 record 的 projectId/canvasId/canvasName 收敛成 ScreenId 一元（ui-split 无项目/画布维度）;
/// ContentId 保留通用语义（本次产物归属的内容键,由提交方给,如 screen 里的元素 id）。
/// 视频/音频/本地批处理（抠图/像素化/合成）专属字段随通道裁掉。
/// </summary>
public sealed class GenerateRecord
{
    public string TaskId { get; set; } = "";
    /// <summary>本任务归属的 screen id；资产命名与记录面板都按它归档。</summary>
    public string ScreenId { get; set; } = "";
    public string ContentId { get; set; } = "";
    /// <summary>pending / running / done / failed / cancelled（与 TaskStatus 对齐的小写）。</summary>
    public string Status { get; set; } = "pending";
    public string ProviderId { get; set; } = "";
    /// <summary>厂商侧任务 id(任务式通道 SubmitAsync 拿到即落盘)——后端重启后凭它续跑轮询。同步通道为 null。</summary>
    public string? ProviderTaskId { get; set; }
    public string Adapter { get; set; } = "";           // model.adapter(协议适配器标识)
    public string MediaKind { get; set; } = "image";    // ui-split 只产 "image"
    public string Model { get; set; } = "";
    /// <summary>
    /// 任务角色（providers.json 的 capabilities.tasks 里声明的名字，如 "remove_split" / "editor_inpaint"）。
    /// 普通生图为空。角色只记「这条任务是按哪个角色选的模型」，供记录面板区分、
    /// 供拆 UI 流水线按角色取产物；它不参与重放参数解释（那是 NodeParameters 的事）。
    /// </summary>
    public string? Role { get; set; }
    public string Prompt { get; set; } = "";
    /// <summary>
    /// 抠图提示词（移除拆图类任务的抠图段；提交时如实记下 <c>ImageTaskRequest.CutoutPrompt</c>，
    /// 与 <see cref="Prompt"/>（移除提示词）分开存）。非抠图类任务为 null。只读展示用，不参与重放解释。
    /// </summary>
    public string? CutoutPrompt { get; set; }
    public string Aspect { get; set; } = "";
    /// <summary>分辨率档位(图片 1k/2k/4k 等,与提交时一致;重试记录靠它原样重发)。</summary>
    public string Size { get; set; } = "";
    /// <summary>显式像素宽(覆盖 Size 档位,与提交时一致)。null=未指定。</summary>
    public int? Width { get; set; }
    /// <summary>显式像素高。同 Width。</summary>
    public int? Height { get; set; }
    /// <summary>图片质量档位(low/medium/high 等,与提交时一致;重试记录靠它原样重发)。null=未指定。</summary>
    public string? Quality { get; set; }
    public int Count { get; set; }
    /// <summary>种子全域 int32 口径(0..2147483647)。旧档出域大值由持久层读入时收敛为 null。</summary>
    public int? Seed { get; set; }
    public string[] RefVariantIds { get; set; } = Array.Empty<string>();
    /// <summary>
    /// 提交瞬间的全参数快照。采用 JSON 字典而非字段白名单，未知的新参数也原样落盘。
    /// </summary>
    public Dictionary<string, JsonElement> NodeParameters { get; set; } = new(StringComparer.Ordinal);
    /// <summary>提交瞬间冻结的图层条件（mask / guidance）；用于下游能力校验与任务重放。</summary>
    public Media.LayerSubmissionSet Layers { get; set; } = Media.LayerSubmissionSet.Empty;
    public VariantId[] ResultVariantIds { get; set; } = Array.Empty<VariantId>();
    public DateTime CreatedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
    public string? Error { get; set; }
    /// <summary>厂商侧本任务消耗数量（有则填；RunningHub=coins 等）。</summary>
    public decimal? CostAmount { get; set; }
    /// <summary>消耗单位：coins / credits / CNY 等；无消耗时为 null。</summary>
    public string? CostUnit { get; set; }
    /// <summary>下载进度（Downloading 相节流更新）：产物字节取回中已收字节。非下载相无意义，前端只在 downloading 态消费。</summary>
    public long? DownloadReceivedBytes { get; set; }
    /// <summary>下载进度：总字节（响应无 Content-Length 时 null，前端退化为已收 MB 显示）。</summary>
    public long? DownloadTotalBytes { get; set; }
    /// <summary>
    /// 任务式图生图 provider 侧返回的裁剪矩形（原图像素，x/y/w/h）：移除拆图工作流自己把蒙版附近裁出来处理、
    /// 再贴回原位，这个矩形就是「结果底图里真正变了的那一块」。拆 UI 流水线必须靠它把一批并行任务的结果
    /// 只贴回各自范围（§4.4），丢了这个字段就只能整张替换、互相覆盖。
    /// 普通生图为 null。只活在 ImageTaskPollResult 侧信道里的话，进程一重启就没了。
    /// </summary>
    public int? CropX { get; set; }
    public int? CropY { get; set; }
    public int? CropW { get; set; }
    public int? CropH { get; set; }
    /// <summary>
    /// 移除链实际发图与贴回的裁剪外扩框（原图像素，x/y/w/h；= 移除链 RemoveMask）。
    /// 采纳写回工作底图时与发图逻辑严格同框：只在它之内把模型返回的干净移除结果贴回。
    /// 老记录或未单独回报此字段的通道为 null（由 UiSplitService.RemovePasteBox 按外扩倍数与 CropRect 推导）。
    /// </summary>
    public int? RemoveCropX { get; set; }
    public int? RemoveCropY { get; set; }
    public int? RemoveCropW { get; set; }
    public int? RemoveCropH { get; set; }
}
