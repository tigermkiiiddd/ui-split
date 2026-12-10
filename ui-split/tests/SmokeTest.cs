using System;
using System.IO;
using System.Threading.Tasks;
using SpritePipeline.Core.Server;
using UiSplitServer.Db;
using Xunit;

namespace UiSplitServer.Tests;

public class SmokeTest
{
    static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ui-split-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void Options_Parse_PortAndListen()
    {
        var o1 = Options.Parse(new[] { "--port", "9001", "--listen", "0.0.0.0" });
        Assert.Equal(9001, o1.Port);
        Assert.Equal("0.0.0.0", o1.Listen);

        var o2 = Options.Parse(new[] { "--port=9002" });
        Assert.Equal(9002, o2.Port);

        Assert.Throws<ArgumentException>(() => Options.Parse(new[] { "--bogus" }));
        Assert.Throws<ArgumentException>(() => Options.Parse(new[] { "--port" }));
    }

    [Fact]
    public void StudioDb_ScreenRoundtrip()
    {
        var dir = TempDir();
        try
        {
            using var db = StudioDb.Open(Path.Combine(dir, "studio.db"));
            var now = DateTime.UtcNow.ToString("o");

            var created = db.CreateScreen("scr_test", "主界面", now);
            Assert.Equal("主界面", created.Name);

            Assert.True(db.SetScreenLayout("scr_test", """{"nodes":[{"id":"n1","bbox":{"x":0,"y":0,"w":100,"h":40}}]}""", now));
            var fetched = db.GetScreen("scr_test");
            Assert.NotNull(fetched);
            Assert.Contains("n1", fetched!.LayoutJson);

            db.SaveVersion(new StudioDb.VersionRow("scr_test", "v1", "scr_test/t1/v0.png", null, 1920, 1080, now));
            Assert.True(db.SetCurrentVersion("scr_test", "v1", now));
            Assert.Equal("v1", db.GetScreen("scr_test")!.CurrentVersionId);

            var versions = db.ListVersions("scr_test");
            Assert.Single(versions);
            Assert.Equal(1920, versions[0].Width);

            db.SaveVariant(new StudioDb.VariantRow("scr_test/t1/v0.png", "scr_test", "screens/scr_test/t1_v0.png", "images", 1234, now, null));
            Assert.NotNull(db.GetVariant("scr_test/t1/v0.png"));

            Assert.Equal(1, db.AllocateAssetSequence("scr_test", "t1"));
            Assert.Equal(2, db.AllocateAssetSequence("scr_test", "t1"));

            Assert.True(db.DeleteScreen("scr_test"));
            Assert.Null(db.GetScreen("scr_test"));
            Assert.Empty(db.ListVersions("scr_test"));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Health_And_Events_Routes()
    {
        var dir = TempDir();
        try
        {
            using var db = StudioDb.Open(Path.Combine(dir, "studio.db"));
            var app = new StudioApp(db, new Options { Root = dir });

            var health = await app.Router.DispatchAsync(new ApiRequest { Method = "GET", Path = "/api/health" }, default);
            Assert.NotNull(health);
            Assert.Equal(200, health!.Status);
            Assert.Contains("\"ok\":true", health.BodyText);

            var events = await app.Router.DispatchAsync(new ApiRequest { Method = "GET", Path = "/api/events" }, default);
            Assert.NotNull(events);
            Assert.Equal("text/event-stream; charset=utf-8", events!.ContentType);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
