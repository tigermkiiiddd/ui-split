using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SpritePipeline.Core.Config;
using SpritePipeline.Core.Logging;

namespace SpritePipeline.Core.Providers;

/// <summary>
/// RunningHub 参考素材传输策略：小请求内联 Base64，大请求先经 RH 上传接口换取临时 URL。
/// 原始资产字节只读，不做缩放、重编码或覆盖。
/// 上传端点 /media/upload/binary 实测同时收图/视/音（2026-11-26 探针：mp4→type=video、mp3→type=audio），
/// 所以「只收公网 URL 的模型」（MAGI-2 三端点）也走同一个上传入口。
/// </summary>
internal static class RunningHubReferenceTransport
{
    internal static async Task<(List<string> Urls, bool Inlined)> ResolveImageUrlsAsync(
        byte[][] refs,
        ProviderModel model,
        IReferenceImagePreprocessor? imagePreprocessor,
        string baseUrl,
        string apiKey,
        HttpClient http,
        CancellationToken ct,
        bool forceUpload = false)
    {
        var capability = model.Capabilities.ReferenceImageTransport
            ?? throw new InvalidOperationException(
                $"模型 {model.Id} 未配置 capabilities.referenceImageTransport，无法决定参考图使用 Base64 还是上传 URL");
        ValidateCapability(model.Id, capability);

        var preparedRefs = await PrepareRefsAsync(refs, model.Id, capability, imagePreprocessor, ct);
        var rawBytes = SumBytes(preparedRefs);
        var encodedBytes = EstimateInlineBytes(preparedRefs);

        var canInline = !forceUpload
            && capability.SupportsBase64
            && preparedRefs.Length <= capability.Base64MaxRefs
            && !Array.Exists(preparedRefs, bytes => bytes.LongLength > capability.Base64MaxBytesPerRef)
            && encodedBytes <= capability.Base64MaxEncodedBytes;
        if (canInline)
        {
            PipeLog.Info("RunningHub", $"参考图传输 model={model.Id} strategy=base64 refs={preparedRefs.Length} rawBytes={rawBytes} encodedBytes={encodedBytes}");
            var inlineUrls = new List<string>(preparedRefs.Length);
            foreach (var bytes in preparedRefs)
            {
                var (mime, _) = SniffImage(bytes);
                inlineUrls.Add($"data:{mime};base64," + Convert.ToBase64String(bytes));
            }
            return (inlineUrls, true);
        }

        if (!capability.SupportsUpload)
        {
            throw new InvalidOperationException(
                $"模型 {model.Id} 的参考图无法内联，且 capabilities.referenceImageTransport.supportsUpload=false"
                + $"（refs={preparedRefs.Length}, rawBytes={rawBytes}, encodedBytes={encodedBytes}）");
        }

        PipeLog.Info("RunningHub", $"参考图传输 model={model.Id} strategy=upload refs={preparedRefs.Length} rawBytes={rawBytes} encodedBytes={encodedBytes}");
        var uploadedUrls = new List<string>(preparedRefs.Length);
        for (var i = 0; i < preparedRefs.Length; i++)
            uploadedUrls.Add(await UploadImageAsync(preparedRefs[i], i, baseUrl, apiKey, http, ct));
        return (uploadedUrls, false);
    }

    static async Task<byte[][]> PrepareRefsAsync(
        byte[][] refs,
        string modelId,
        ReferenceImageTransportCapabilities capability,
        IReferenceImagePreprocessor? imagePreprocessor,
        CancellationToken ct)
    {
        if (capability.MaxBytesPerRef <= 0)
            return refs;

        var prepared = new byte[refs.Length][];
        for (var i = 0; i < refs.Length; i++)
        {
            var source = refs[i];
            if (source.LongLength <= capability.MaxBytesPerRef)
            {
                prepared[i] = source;
                continue;
            }
            if (!capability.ResizeOversized)
            {
                throw new InvalidOperationException(
                    $"模型 {modelId} 的第 {i + 1} 张参考图为 {source.LongLength} bytes，"
                    + $"超过 maxBytesPerRef={capability.MaxBytesPerRef}，且 resizeOversized=false");
            }
            if (imagePreprocessor == null)
                throw new InvalidOperationException($"模型 {modelId} 需要缩小超限参考图，但后端未装配 IReferenceImagePreprocessor");

            PipeLog.Info("RunningHub", $"参考图缩小开始 model={modelId} index={i + 1} bytes={source.LongLength} limit={capability.MaxBytesPerRef}");
            var resized = await imagePreprocessor.ResizeToFitAsync(source, capability.MaxBytesPerRef, ct);
            if (resized.Length == 0 || resized.LongLength > capability.MaxBytesPerRef)
            {
                throw new InvalidOperationException(
                    $"模型 {modelId} 的第 {i + 1} 张参考图缩小后仍为 {resized.LongLength} bytes，"
                    + $"超过 maxBytesPerRef={capability.MaxBytesPerRef}");
            }
            PipeLog.Info("RunningHub", $"参考图缩小完成 model={modelId} index={i + 1} before={source.LongLength} after={resized.LongLength}");
            prepared[i] = resized;
        }
        return prepared;
    }

    static void ValidateCapability(string modelId, ReferenceImageTransportCapabilities capability)
    {
        if (!capability.SupportsBase64 && !capability.SupportsUpload)
            throw new InvalidOperationException($"模型 {modelId} 的 capabilities.referenceImageTransport 未启用任何传输方式");
        if (capability.SupportsBase64
            && (capability.Base64MaxRefs <= 0
                || capability.Base64MaxBytesPerRef <= 0
                || capability.Base64MaxEncodedBytes <= 0))
        {
            throw new InvalidOperationException(
                $"模型 {modelId} 的 Base64 传输阈值必须全部大于 0"
                + "（base64MaxRefs/base64MaxBytesPerRef/base64MaxEncodedBytes）");
        }
    }

    static async Task<string> UploadImageAsync(
        byte[] bytes,
        int index,
        string baseUrl,
        string apiKey,
        HttpClient http,
        CancellationToken ct)
    {
        var (mime, extension) = SniffImage(bytes);
        return await UploadMediaAsync(bytes, $"ref-{index + 1}", mime, extension, baseUrl, apiKey, http, ct);
    }

    /// <summary>
    /// 通用上传：一张图/一段视频/一段音频 → 公网 URL（响应 data.download_url）。
    /// nameHint 只用于生成上传文件名，不含业务含义。传输层异常重试 3 次，业务失败直接抛。
    /// </summary>
    internal static async Task<string> UploadMediaAsync(
        byte[] bytes,
        string nameHint,
        string mime,
        string extension,
        string baseUrl,
        string apiKey,
        HttpClient http,
        CancellationToken ct)
    {
        Exception? lastTransport = null;
        for (var attempt = 1; attempt <= UploadMaxAttempts; attempt++)
        {
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            PipeLog.Info("RunningHub", $"素材上传开始 {nameHint} bytes={bytes.LongLength} mime={mime}"
                + (attempt > 1 ? $" attempt={attempt}/{UploadMaxAttempts}" : ""));
            try
            {
                using var multipart = new MultipartFormDataContent();
                using var file = new ByteArrayContent(bytes);
                file.Headers.ContentType = new MediaTypeHeaderValue(mime);
                multipart.Add(file, "file", $"{nameHint}.{extension}");

                using var request = new HttpRequestMessage(HttpMethod.Post, baseUrl.TrimEnd('/') + "/media/upload/binary");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                request.Content = multipart;

                using var response = await http.SendAsync(request, ct);
                var responseText = await response.Content.ReadAsStringAsync(ct);
                if (!response.IsSuccessStatusCode)
                {
                    PipeLog.Error("RunningHub", $"素材上传失败 {nameHint} HTTP {(int)response.StatusCode} {stopwatch.ElapsedMilliseconds}ms: {PipeLog.Trunc(responseText, 500)}");
                    throw new InvalidOperationException($"RunningHub 素材上传失败 HTTP {(int)response.StatusCode}: {responseText}");
                }

                using var doc = JsonDocument.Parse(responseText);
                var root = doc.RootElement;
                if (!root.TryGetProperty("code", out var code)
                    || code.ValueKind != JsonValueKind.Number
                    || code.GetInt32() != 0)
                {
                    PipeLog.Error("RunningHub", $"素材上传失败 {nameHint} HTTP 200 {stopwatch.ElapsedMilliseconds}ms: {PipeLog.Trunc(responseText, 500)}");
                    throw new InvalidOperationException("RunningHub 素材上传失败: " + responseText);
                }
                if (!root.TryGetProperty("data", out var data)
                    || !data.TryGetProperty("download_url", out var url)
                    || string.IsNullOrWhiteSpace(url.GetString()))
                {
                    PipeLog.Error("RunningHub", $"素材上传响应缺字段 {nameHint} {stopwatch.ElapsedMilliseconds}ms: {PipeLog.Trunc(responseText, 500)}");
                    throw new InvalidOperationException("RunningHub 素材上传响应无 data.download_url: " + responseText);
                }
                PipeLog.Info("RunningHub", $"素材上传完成 {nameHint} bytes={bytes.LongLength} {stopwatch.ElapsedMilliseconds}ms");
                return url.GetString()!;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && IsTransientTransport(ex) && attempt < UploadMaxAttempts)
            {
                lastTransport = ex;
                PipeLog.Error("RunningHub",
                    $"素材上传传输异常 {nameHint} attempt={attempt}/{UploadMaxAttempts} {stopwatch.ElapsedMilliseconds}ms: {ex.Message}，将重试");
                await Task.Delay(UploadRetryDelay, ct);
            }
        }
        throw new InvalidOperationException(
            $"RunningHub 素材上传连续 {UploadMaxAttempts} 次传输异常: {lastTransport?.Message}", lastTransport);
    }

    const int UploadMaxAttempts = 3;
    static readonly TimeSpan UploadRetryDelay = TimeSpan.FromSeconds(2);

    /// <summary>传输层异常(连接中断/对端提前关流)——不等于厂商业务失败。</summary>
    static bool IsTransientTransport(Exception ex)
        => ex is HttpRequestException or System.IO.IOException
            || (ex is TaskCanceledException && ex.InnerException is System.IO.IOException);

    static long SumBytes(byte[][] refs)
    {
        long total = 0;
        foreach (var bytes in refs) total += bytes.LongLength;
        return total;
    }

    static long EstimateInlineBytes(byte[][] refs)
    {
        long total = 0;
        foreach (var bytes in refs)
        {
            var (mime, _) = SniffImage(bytes);
            total += $"data:{mime};base64,".Length;
            total += 4 * ((bytes.LongLength + 2) / 3);
        }
        return total;
    }

    internal static (string mime, string extension) SniffImage(byte[] bytes)
    {
        if (bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
            return ("image/png", "png");
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            return ("image/jpeg", "jpg");
        if (bytes.Length >= 12 && bytes[0] == 'R' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == 'F'
            && bytes[8] == 'W' && bytes[9] == 'E' && bytes[10] == 'B' && bytes[11] == 'P')
            return ("image/webp", "webp");
        return ("image/png", "png");
    }
}
