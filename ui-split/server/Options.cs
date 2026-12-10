using System;
using System.IO;

namespace UiSplitServer;

public sealed class Options
{
    public int Port { get; init; } = 7860;
    public string Listen { get; init; } = "127.0.0.1";
    /// <summary>应用根：www/、config/、.gen/ 都落在它下面。</summary>
    public string Root { get; init; } = "";
    public string DataRoot => Path.Combine(Root, ".gen");
    public string WwwRoot => Path.Combine(Root, "www");
    public string ConfigRoot => Path.Combine(Root, "config");

    /// <summary>
    /// 参数两种写法等价：--port=7860 与 --port 7860。未知参数启动即报错（对齐老仓库口径）。
    /// 端口缺省取环境变量 PORT（创空间/容器注入），再缺省 7860。
    /// </summary>
    public static Options Parse(string[] args)
    {
        int? port = null;
        string? listen = null;
        string? root = null;
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            string? value = null;
            string name;
            var eq = a.IndexOf('=');
            if (eq > 0)
            {
                name = a[..eq];
                value = a[(eq + 1)..];
            }
            else
            {
                name = a;
                if (i + 1 < args.Length && !args[i + 1].StartsWith('-')) value = args[++i];
            }
            switch (name)
            {
                case "--port": port = int.Parse(value ?? throw MissingValue(name)); break;
                case "--listen": listen = value ?? throw MissingValue(name); break;
                case "--root": root = value ?? throw MissingValue(name); break;
                default:
                    throw new ArgumentException($"未知参数 '{name}'。支持：--port --listen --root");
            }
        }
        if (port == null && int.TryParse(Environment.GetEnvironmentVariable("PORT"), out var envPort) && envPort > 0)
            port = envPort;

        return new Options
        {
            Port = port ?? 7860,
            Listen = listen ?? "127.0.0.1",
            Root = root ?? ResolveRoot(),
        };
    }

    static ArgumentException MissingValue(string name) => new($"参数 {name} 缺少值");

    /// <summary>
    /// 应用根解析：exe 目录下有 www/index.html 就用它（Docker：WORKDIR /app，二进制与 www 同级）；
    /// 否则从 exe 目录逐级向上找 ui-split 目录（开发：dotnet run 从 bin/ 里跑）。
    /// </summary>
    public static string ResolveRoot()
    {
        var dir = AppContext.BaseDirectory;
        if (File.Exists(Path.Combine(dir, "www", "index.html"))) return dir;
        for (string? probe = Path.GetFullPath(dir); probe != null; probe = Path.GetDirectoryName(probe))
        {
            var candidate = Path.Combine(probe, "ui-split");
            if (Directory.Exists(candidate) && Directory.Exists(Path.Combine(candidate, "server")))
                return candidate;
        }
        return Path.GetFullPath(dir);
    }
}
