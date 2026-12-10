using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SpritePipeline.Core.Logging;
using SpritePipeline.Core.Store;

namespace SpritePipeline.Core.Project;

/// <summary>
/// 内置演示项目加载器（<c>demo/anime-home-1080p/</c>）。
///
/// 职责单一：从仓库随带的散文件目录装配出一份合法的 <c>.uisp.zip</c> 字节，把所有身份（screenId / versionKey /
/// jobId / taskId）按目标身份重排后，**直接交给 <see cref="ProjectFileService.Import"/> 落库**（AGENTS §18：
/// 导入逻辑只此一份，不另写第二套持久化）。加载即克隆一份全新的可编辑演示工程
/// （独立 screenId / versionKey / jobId / taskId），加载后完全可编辑、可重抠、可对话、可导出。
/// </summary>
public sealed class DemoProjectService
{
    const string Module = "DemoProject";

    /// <summary>默认演示项目目录名（位于 <c>&lt;root&gt;/demo/&lt;id&gt;</c>）。</summary>
    public const string DefaultDemoId = "anime-home-1080p";

    static readonly JsonSerializerOptions WriteOpts = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    static readonly Regex OldTaskIdPattern = new(@"\btask_\d+\b", RegexOptions.Compiled);

    readonly string _demoDir;
    readonly IStudioStore _store;
    readonly ProjectFileService _projectFiles;

    public DemoProjectService(string rootDir, IStudioStore store, ProjectFileService projectFiles)
    {
        _demoDir = Path.Combine(rootDir, "demo", DefaultDemoId);
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _projectFiles = projectFiles ?? throw new ArgumentNullException(nameof(projectFiles));
    }

    public bool IsAvailable => File.Exists(Path.Combine(_demoDir, "manifest.json"));

    public sealed record LoadDemoResult(
        string ScreenId, string VersionKey, string Name, int Width, int Height, bool ReadOnly);

    /// <summary>克隆一份全新的可编辑演示工程（独立 screenId / versionKey / jobId / taskId）。</summary>
    public LoadDemoResult Load()
    {
        var newScreenId = $"scr_{Guid.NewGuid():N}"[..12];
        var newVersionKey = $"ver_{Guid.NewGuid():N}"[..20];
        var newJobId = $"uis_{Guid.NewGuid():N}"[..12];
        var zipBytes = BuildRebasedZip(newScreenId, newVersionKey, newJobId, allocateFreshTasks: true);
        var imported = _projectFiles.Import(zipBytes);
        PipeLog.Info(Module, $"已加载演示工程 screen={imported.ScreenId} assets={imported.AssetCount}");
        return new LoadDemoResult(imported.ScreenId, imported.VersionKey, imported.Name, imported.Width, imported.Height, ReadOnly: false);
    }

    byte[] BuildRebasedZip(string targetScreenId, string targetVersionKey, string targetJobId, bool allocateFreshTasks)
    {
        if (!IsAvailable)
            throw new ProjectFileRefusedException(404, "当前部署未包含演示项目文件（demo/anime-home-1080p）");

        var manifestText = File.ReadAllText(Path.Combine(_demoDir, "manifest.json"), Encoding.UTF8);
        var layerDocText = File.ReadAllText(Path.Combine(_demoDir, "layerdoc.json"), Encoding.UTF8);
        var jobsText = File.ReadAllText(Path.Combine(_demoDir, "jobs.json"), Encoding.UTF8);
        var tasksText = File.ReadAllText(Path.Combine(_demoDir, "tasks.json"), Encoding.UTF8);
        var compositeBytes = File.ReadAllBytes(Path.Combine(_demoDir, "composite.png"));

        var manifestNode = JsonNode.Parse(manifestText) as JsonObject
                           ?? throw new InvalidOperationException("demo manifest.json 不是对象");
        var srcScreenId = manifestNode["screenId"]?.GetValue<string>()
                          ?? throw new InvalidOperationException("demo manifest.json 缺少 screenId");
        var srcVersionKey = manifestNode["versionKey"]?.GetValue<string>()
                            ?? throw new InvalidOperationException("demo manifest.json 缺少 versionKey");

        var jobsNode = JsonNode.Parse(jobsText) as JsonObject;
        var srcJobId = jobsNode?["jobs"]?[0]?["jobId"]?.GetValue<string>() ?? "uis_demo_anime_home";

        // 收集所有出现过的 task_<n>，按顺序分配全局唯一新任务号，防止多租户或与既有任务撞号
        var taskIdMap = new Dictionary<string, string>(StringComparer.Ordinal);
        if (allocateFreshTasks)
        {
            foreach (var txt in new[] { manifestText, layerDocText, jobsText, tasksText })
            {
                foreach (Match m in OldTaskIdPattern.Matches(txt))
                {
                    if (!taskIdMap.ContainsKey(m.Value))
                        taskIdMap[m.Value] = $"task_{_store.AllocateTaskSequence()}";
                }
            }
        }

        string Rewrite(string text)
        {
            var s = text;
            if (taskIdMap.Count > 0)
                s = OldTaskIdPattern.Replace(s, m => taskIdMap.TryGetValue(m.Value, out var mapped) ? mapped : m.Value);
            if (!string.Equals(srcScreenId, targetScreenId, StringComparison.Ordinal))
            {
                s = s.Replace($"scr_{srcScreenId}/", $"scr_{targetScreenId}/", StringComparison.Ordinal);
                s = s.Replace($"\"{srcScreenId}\"", $"\"{targetScreenId}\"", StringComparison.Ordinal);
            }
            if (!string.Equals(srcVersionKey, targetVersionKey, StringComparison.Ordinal))
                s = s.Replace($"\"{srcVersionKey}\"", $"\"{targetVersionKey}\"", StringComparison.Ordinal);
            if (!string.Equals(srcJobId, targetJobId, StringComparison.Ordinal))
                s = s.Replace($"\"{srcJobId}\"", $"\"{targetJobId}\"", StringComparison.Ordinal);
            return s;
        }

        var rebasedManifest = Rewrite(manifestText);
        var rebasedLayerDoc = Rewrite(layerDocText);
        var rebasedJobs = Rewrite(jobsText);
        var rebasedTasks = Rewrite(tasksText);

        var rebasedManifestObj = JsonNode.Parse(rebasedManifest) as JsonObject
                                 ?? throw new InvalidOperationException("重排后 manifest.json 非法");
        var assetsArr = rebasedManifestObj["assets"] as JsonArray;

        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteEntry(zip, "manifest.json", Encoding.UTF8.GetBytes(rebasedManifest));
            WriteEntry(zip, "layerdoc.json", Encoding.UTF8.GetBytes(rebasedLayerDoc));
            WriteEntry(zip, "jobs.json", Encoding.UTF8.GetBytes(rebasedJobs));
            WriteEntry(zip, "tasks.json", Encoding.UTF8.GetBytes(rebasedTasks));
            WriteEntry(zip, "composite.png", compositeBytes);

            if (assetsArr != null)
            {
                foreach (var item in assetsArr)
                {
                    var relPath = item?["path"]?.GetValue<string>();
                    if (string.IsNullOrWhiteSpace(relPath)) continue;
                    var fullPath = Path.Combine(_demoDir, relPath.Replace('/', Path.DirectorySeparatorChar));
                    WriteEntry(zip, relPath, File.ReadAllBytes(fullPath));
                }
            }
        }
        return ms.ToArray();
    }

    static void WriteEntry(ZipArchive zip, string path, byte[] bytes)
    {
        var entry = zip.CreateEntry(path, CompressionLevel.NoCompression);
        entry.LastWriteTime = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
        using var s = entry.Open();
        s.Write(bytes, 0, bytes.Length);
    }
}
