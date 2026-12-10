using System;
using System.IO;
using System.Text;
using System.Threading;
using SpritePipeline.Core.Logging;
using UiSplitServer.Db;

namespace UiSplitServer;

public static class Program
{
    public static int Main(string[] args)
    {
        // 原生依赖自检（Dockerfile 构建时跑）：只做检查不起服务。
        if (args.Length == 1 && args[0] == "--selftest") return NativeSelfTest.Run();
        try
        {
            Console.OutputEncoding = Encoding.UTF8;
            var options = Options.Parse(args);
            Directory.CreateDirectory(options.DataRoot);
            PipeLog.Init(Path.Combine(options.DataRoot, "logs"));
            PipeLog.Info("Main", $"ui-split-server 启动 port={options.Port} listen={options.Listen} root={options.Root}");

            using var db = StudioDb.Open(Path.Combine(options.DataRoot, "studio.db"));
            var app = new StudioApp(db, options);
            var server = new SpritePipeline.Core.Server.HttpServer(options.Port, options.WwwRoot, app.Router, options.Listen);
            server.Start();
            PipeLog.Info("Main", $"listening http://{options.Listen}:{options.Port}/ www={options.WwwRoot}");

            // 优雅退出：Ctrl+C / SIGTERM（容器 stop）→ 停监听、关库。
            using var done = new ManualResetEventSlim(false);
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; done.Set(); };
            AppDomain.CurrentDomain.ProcessExit += (_, _) => done.Set();
            done.Wait();
            PipeLog.Info("Main", "收到退出信号，关停");
            server.Stop();
            return 0;
        }
        catch (Exception ex)
        {
            PipeLog.Error("Main", $"启动失败: {ex.Message}", ex);
            return 1;
        }
    }
}
