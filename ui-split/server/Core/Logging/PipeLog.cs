using System;
using System.IO;
using System.Linq;
using System.Text;

namespace SpritePipeline.Core.Logging;

/// <summary>
/// 文件日志。全链路埋点统一走这里：同时写 Console 和 &lt;logDir&gt;/pipe-yyyyMMdd.log。
/// 后端常被 Godot 插件拉起（stdout 被吞），文件是唯一可靠的排障通道。
/// Init 之前调用只写 Console；文件写失败不拖死业务。
/// </summary>
public static class PipeLog
{
    static readonly object Gate = new();
    static string? _logPath;
    static string? _rawDir;
    static int _rawSeq;

    /// <summary>原始返回留存目录保留的最多文件数（按文件名时间戳序淘汰更旧的）。</summary>
    const int MaxRawDumps = 200;

    /// <summary>
    /// 控制台输出目的地。默认 false=stdout；MCP stdio 模式必须设 true=stderr
    /// （stdout 是 MCP JSON-RPC 协议通道，任何日志字节都会污染客户端解析）。
    /// 文件日志（.gen/logs）不受此开关影响。
    /// </summary>
    public static bool UseStderr { get; set; }

    /// <summary>初始化日志目录（.gen/logs）。目录不存在则创建。重复调用切换目录。</summary>
    public static void Init(string logDir)
    {
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(logDir);
                _logPath = Path.Combine(logDir, $"pipe-{DateTime.Now:yyyyMMdd}.log");
            }
            catch (Exception ex)
            {
                _logPath = null;
                Console.WriteLine($"[PipeLog] 日志目录不可用 {logDir}: {ex.Message}");
            }
            try
            {
                _rawDir = Path.Combine(logDir, "raw");
                Directory.CreateDirectory(_rawDir);
                var stale = new DirectoryInfo(_rawDir).GetFiles("*.txt")
                    .OrderByDescending(f => f.Name).Skip(MaxRawDumps);
                foreach (var f in stale) f.Delete();
            }
            catch (Exception ex)
            {
                _rawDir = null;
                Console.WriteLine($"[PipeLog] 原始留存目录不可用 {logDir}: {ex.Message}");
            }
        }
    }

    public static void Info(string module, string message) => Write("INFO", module, message, null);

    public static void Warn(string module, string message) => Write("WARN", module, message, null);

    public static void Error(string module, string message, Exception? ex = null) => Write("ERROR", module, message, ex);

    /// <summary>截断长文本(日志用,如厂商响应体)。</summary>
    public static string Trunc(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    /// <summary>
    /// 模型原始返回全量留存（不截断），落 &lt;logDir&gt;/raw/。解析器只保留自己认识的字段不算凭证，
    /// 排障以上游原文为准（如思考被上游摘要/截断时，对照 Raw 即可定责）。文件名含时间戳与序号。
    /// 返回落盘路径；未 Init 或写失败返回 null，不拖死业务。
    /// </summary>
    public static string? Dump(string tag, string content)
    {
        lock (Gate)
        {
            if (_rawDir == null) return null;
            try
            {
                var path = Path.Combine(_rawDir, $"{DateTime.Now:yyyyMMdd-HHmmss-fff}-{_rawSeq++:D4}-{tag}.txt");
                File.WriteAllText(path, content);
                return path;
            }
            catch { return null; }
        }
    }

    static void Write(string level, string module, string message, Exception? ex)
    {
        var sb = new StringBuilder();
        sb.Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"))
          .Append(" [").Append(level).Append(']')
          .Append(" [").Append(module).Append("] ")
          .Append(message);
        if (ex != null) sb.AppendLine().Append(ex);
        var line = sb.ToString();

        lock (Gate)
        {
            // 控制台写失败不拖死业务：被 MCP 薄转接拉起的后端，其 stdout/stderr 接在已可能退出的父进程管道上，
            // 父进程先走时写控制台会抛 IOException——文件日志仍须落盘（它才是可追的留痕）。
            try
            {
                (UseStderr ? Console.Error : Console.Out).WriteLine(line);
            }
            catch { /* 控制台管道已断：只丢控制台输出 */ }
            if (_logPath == null) return;
            try
            {
                File.AppendAllText(_logPath, line + Environment.NewLine);
            }
            catch { /* 日志写失败不拖死业务 */ }
        }
    }
}
