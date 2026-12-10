using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using SpritePipeline.Core.Config;
using SpritePipeline.Core.UiSplit;

namespace SpritePipeline.Core.Providers;

/// <summary>
/// MOSS 结构化版面 → 官方模型输入 JSON 的唯一机械翻译器（纯函数，零副作用）。
/// 完整复刻经 A/B 验证的规则：
/// - 坐标按 <c>targetW/targetH</c>（缺省取 <c>doc.Width/Height</c>）线性投影并平移至画布中心原点 <c>[y1, x1, y2, x2]</c> 整数；
/// - 展开全部词库与结构短语（RTL 分格编号、内嵌格/破框、<c>PanelCount</c>/<c>TextLock</c>/<c>BubbleRule</c>/<c>NoLettering</c>、
///   <c>style</c>/<c>shape</c>/<c>frame</c>/<c>camera</c>/<c>bubble</c>/<c>font</c>/<c>characterTag</c>/<c>characters</c>）；
/// - 严格白名单单行紧凑序列化（中文直出，不转义 <c>\uXXXX</c>）：
///   根键序 <c>summary → items → bbox_coord_space:"abs_centralized" → bbox_format:"yxyx"</c>；
///   item 严格 6 键 <c>label → caption → bbox → text → tags → palette</c>（编辑器与内部字段 0 泄露、空数组不输出）。
/// </summary>
public static class MossLayoutTranslator
{
    /// <summary>MOSS 提示词上限（字符，按机械翻译后的 JSON 计）：版面书写提醒口径，超出不拦截、如实回执。</summary>
    public const int MossPromptCharLimit = 4000;

    /// <summary>压进邻格的面积占框自身面积的下限；低于它视为框边擦过格线，不算出框。</summary>
    const double BreakoutMinShare = 0.10;

    static readonly string[] PanelWords =
    {
        "ONE", "TWO", "THREE", "FOUR", "FIVE", "SIX", "SEVEN", "EIGHT", "NINE", "TEN",
        "ELEVEN", "TWELVE", "THIRTEEN", "FOURTEEN", "FIFTEEN", "SIXTEEN", "SEVENTEEN", "EIGHTEEN", "NINETEEN", "TWENTY",
    };

    public static string PanelWord(int index) =>
        index >= 0 && index < PanelWords.Length ? PanelWords[index] : (index + 1).ToString();

    /// <summary>
    /// 把强类型 <see cref="MossLayoutDoc"/> 机械翻译成 MOSS 模型官方输入口径 JSON（单行紧凑、中文直出、严格白名单）。
    /// </summary>
    public static string ToModelJson(
        MossLayoutDoc doc,
        MossLayoutPresetCatalog? presets = null,
        int targetW = 0,
        int targetH = 0)
    {
        ArgumentNullException.ThrowIfNull(doc);

        if (doc.Width <= 0 || doc.Height <= 0)
            throw new InvalidOperationException(
                $"版面画布尺寸无效（{doc.Width}x{doc.Height}），无法投影坐标到模型口径");

        var catalog = presets ?? new MossLayoutPresetCatalog();
        var snip = catalog.Snippets;
        var summary = doc.Summary ?? new MossLayoutSummary();
        var items = doc.Items ?? Array.Empty<MossLayoutItem>();

        var effectiveW = targetW > 0 ? targetW : doc.Width;
        var effectiveH = targetH > 0 ? targetH : doc.Height;
        var scaleX = effectiveW / (double)doc.Width;
        var scaleY = effectiveH / (double)doc.Height;
        var halfTargetW = effectiveW / 2.0;
        var halfTargetH = effectiveH / 2.0;

        // ① 坐标投影（左上原点 xywh → 目标画布中心原点 yxyx 整数）+ 收集分格/文字计数
        var projected = new ProjectedBox[items.Count];
        var panelList = new List<PanelBox>();
        var panels = 0;
        var texts = 0;
        var bubbleTexts = 0;

        for (var i = 0; i < items.Count; i++)
        {
            var it = items[i]
                ?? throw new InvalidOperationException($"items[{i}] 不能为 null");
            if (it.Rect == null)
                throw new InvalidOperationException($"items[{i}] 缺少 rect");

            var rx1 = Math.Min(it.Rect.X, it.Rect.X + it.Rect.W);
            var ry1 = Math.Min(it.Rect.Y, it.Rect.Y + it.Rect.H);
            var rx2 = Math.Max(it.Rect.X, it.Rect.X + it.Rect.W);
            var ry2 = Math.Max(it.Rect.Y, it.Rect.Y + it.Rect.H);

            // floor 左上、ceil 右下，按目标画布尺寸线性投影并平移至中心原点（官方编译器口径）
            var x1 = (int)Math.Floor(Math.Floor(rx1 * scaleX) - halfTargetW);
            var y1 = (int)Math.Floor(Math.Floor(ry1 * scaleY) - halfTargetH);
            var x2 = (int)Math.Ceiling(Math.Ceiling(rx2 * scaleX) - halfTargetW);
            var y2 = (int)Math.Ceiling(Math.Ceiling(ry2 * scaleY) - halfTargetH);

            var wx1 = x1 + halfTargetW;
            var wy1 = y1 + halfTargetH;
            var wx2 = x2 + halfTargetW;
            var wy2 = y2 + halfTargetH;
            projected[i] = new ProjectedBox(y1, x1, y2, x2, wx1, wy1, wx2, wy2);

            if (it.Label == "text" && !string.IsNullOrWhiteSpace(it.Text))
            {
                texts++;
                if (!string.IsNullOrWhiteSpace(it.Bubble))
                    bubbleTexts++;
            }

            var isPanel = it.Role == "panel" || !string.IsNullOrWhiteSpace(it.Shape);
            if (isPanel)
            {
                panels++;
                panelList.Add(new PanelBox(i, wx1, wy1, wx2, wy2));
            }
        }

        // ② 分格编号（铺底格按 RTL 阅读顺序优先，内嵌格随后）+ 几何方位句
        var panelPhrase = new Dictionary<int, string>();
        var insets = panelList.Where(p => panelList.Any(host => host.Encloses(p))).ToList();
        var insetSet = new HashSet<int>(insets.Select(p => p.Index));
        var numbered = ReadingOrder(panelList.Where(p => !insetSet.Contains(p.Index)).ToList())
            .Concat(ReadingOrder(insets))
            .ToList();
        for (var i = 0; i < numbered.Count; i++)
        {
            var p = numbered[i];
            panelPhrase[p.Index] = $"PANEL {PanelWord(i)}, {PanelPosition(p, insetSet.Contains(p.Index), effectiveW, effectiveH)}";
        }

        // ③ 破框推导（非格、非文字的框同时压住 ≥2 个非包含关系的格，压进邻格面积 ≥ 10%）
        var breakoutPhrase = numbered.Count < 2
            ? new Dictionary<int, string>()
            : ComputeBreakoutPhrases(items, projected, panelPhrase, numbered);

        // ④ 组装 summary（格数句 / 文字锁 / 气泡规则门禁 / 无文字声明 / 风格置顶 / 角色表殿后）
        var summaryParts = new List<string>();
        if (panels > 0 && !string.IsNullOrWhiteSpace(snip.PanelCount))
        {
            summaryParts.Add(snip.PanelCount
                .Replace("{n}", panels.ToString())
                .Replace("{panels}", panels == 1 ? "panel" : "panels")
                .Replace("{order}", snip.ReadingOrder));
        }

        if (texts > 0)
        {
            if (!string.IsNullOrWhiteSpace(snip.TextLock))
                summaryParts.Add(snip.TextLock
                    .Replace("{panels}", panels.ToString())
                    .Replace("{texts}", texts.ToString()));
            // 关键门禁：无气泡文字块是标题/招牌/游戏UI，全页无气泡时严禁注入 BubbleRule
            if (bubbleTexts > 0 && !string.IsNullOrWhiteSpace(snip.BubbleRule))
                summaryParts.Add(snip.BubbleRule);
        }
        else if (!string.IsNullOrWhiteSpace(snip.NoLettering))
        {
            summaryParts.Add(snip.NoLettering);
        }

        var summaryCaption = summary.Caption ?? "";
        if (summaryParts.Count > 0)
        {
            summaryCaption = string.Join("\n\n",
                summaryParts.Concat(new[] { summaryCaption }).Where(p => !string.IsNullOrWhiteSpace(p)));
        }

        var summaryCanvas = panels >= 2
            ? "multi_panel"
            : (!string.IsNullOrWhiteSpace(summary.Canvas) ? summary.Canvas : "single");

        var summaryMeta = summary.Meta;
        var stylePhrase = MossLayoutPresetCatalog.PhraseOf(catalog.Styles, doc.Style);
        if (stylePhrase != null)
        {
            summaryCaption = string.IsNullOrWhiteSpace(summaryCaption)
                ? stylePhrase
                : $"{stylePhrase}\n\n{summaryCaption}";
            if (summaryMeta == null)
            {
                var presetMeta = catalog.Styles.FirstOrDefault(s => s.Value == doc.Style)?.Meta;
                if (presetMeta is { Count: > 0 })
                    summaryMeta = presetMeta;
            }
        }

        if (doc.Characters is { Count: > 0 })
        {
            var lines = doc.Characters
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => "- " + s)
                .ToList();
            if (lines.Count > 0)
            {
                var block = "<|character_list|>\nCHARACTERS IN THIS PAGE (each one appears only inside its own box):\n"
                    + string.Join("\n", lines)
                    + "\n<|/character_list|>";
                summaryCaption = string.IsNullOrWhiteSpace(summaryCaption)
                    ? block
                    : summaryCaption + "\n\n" + block;
            }
        }

        // ⑤ 组装每个 item 的最终 caption（结构词库短语前置 + 角色归格 + 分格方位 + 破框 + 用户词 + 气泡排版句）
        var pageVertical = doc.Vertical ?? true;
        var itemCaptions = new string[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            var it = items[i];
            var box = projected[i];
            var lettering = string.IsNullOrWhiteSpace(it.Bubble)
                ? null
                : (pageVertical ? snip.TextVertical : snip.TextHorizontal);

            var phrases = new[]
            {
                MossLayoutPresetCatalog.PhraseOf(catalog.Shapes, it.Shape),
                MossLayoutPresetCatalog.IsBleed(catalog.Shapes, it.Shape)
                    ? null
                    : MossLayoutPresetCatalog.PhraseOf(catalog.Frames, it.Frame),
                MossLayoutPresetCatalog.PhraseOf(catalog.Cameras, it.Camera),
                MossLayoutPresetCatalog.PhraseOf(catalog.Bubbles, it.Bubble),
                string.IsNullOrWhiteSpace(it.Font) ? null : $"{it.Font} text",
            };
            var head = string.Join(", ", phrases.Where(p => !string.IsNullOrWhiteSpace(p)));
            var user = it.Caption ?? "";

            if (!string.IsNullOrWhiteSpace(it.CharacterTag))
            {
                var inPanel = "";
                if (numbered.Count > 0)
                {
                    var homeIdx = -1;
                    var homeOverlap = 0.0;
                    for (var pIdx = 0; pIdx < numbered.Count; pIdx++)
                    {
                        var o = numbered[pIdx].OverlapArea(box.Wx1, box.Wy1, box.Wx2, box.Wy2);
                        if (o > homeOverlap)
                        {
                            homeOverlap = o;
                            homeIdx = pIdx;
                        }
                    }
                    if (homeIdx >= 0)
                        inPanel = $"inside PANEL {PanelWord(homeIdx)} only";
                }
                var charPrefix = string.IsNullOrWhiteSpace(inPanel)
                    ? it.CharacterTag
                    : $"{it.CharacterTag}, {inPanel}";
                if (!user.Contains(it.CharacterTag, StringComparison.OrdinalIgnoreCase))
                    user = string.IsNullOrWhiteSpace(user) ? charPrefix : $"{charPrefix}, {user}";
            }

            // 分格方位句（尊重作者手写 PANEL 开头）
            if (panelPhrase.TryGetValue(i, out var pp)
                && !user.TrimStart().StartsWith("PANEL", StringComparison.OrdinalIgnoreCase))
            {
                user = string.IsNullOrWhiteSpace(user) ? pp : $"{pp}, {user}";
            }

            // 出框句（尊重作者手写 broken out）
            if (breakoutPhrase.TryGetValue(i, out var bp)
                && !user.Contains("broken out", StringComparison.OrdinalIgnoreCase))
            {
                user = string.IsNullOrWhiteSpace(user) ? bp : $"{bp}, {user}";
            }

            itemCaptions[i] = string.Join(", ",
                new[] { head, user, lettering }.Where(p => !string.IsNullOrWhiteSpace(p)));
        }

        // ⑥ 严格白名单序列化（Utf8JsonWriter 保证精确键序、单行紧凑、UnsafeRelaxedJsonEscaping 中文直出）
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            Indented = false,
        }))
        {
            writer.WriteStartObject();

            // 1. summary（键序：meta → canvas → caption → palette）
            writer.WritePropertyName("summary");
            writer.WriteStartObject();
            if (summaryMeta is { Count: > 0 })
            {
                writer.WritePropertyName("meta");
                WriteStringArray(writer, summaryMeta);
            }
            writer.WriteString("canvas", summaryCanvas);
            writer.WriteString("caption", summaryCaption);
            if (summary.Palette is { Count: > 0 })
            {
                writer.WritePropertyName("palette");
                WriteStringArray(writer, summary.Palette);
            }
            writer.WriteEndObject();

            // 2. items（每条严格白名单 6 键：label → caption → bbox → text → tags → palette）
            writer.WritePropertyName("items");
            writer.WriteStartArray();
            for (var i = 0; i < items.Count; i++)
            {
                var it = items[i];
                var box = projected[i];
                writer.WriteStartObject();
                writer.WriteString("label", it.Label);
                writer.WriteString("caption", itemCaptions[i]);
                writer.WritePropertyName("bbox");
                writer.WriteStartArray();
                writer.WriteNumberValue(box.Y1);
                writer.WriteNumberValue(box.X1);
                writer.WriteNumberValue(box.Y2);
                writer.WriteNumberValue(box.X2);
                writer.WriteEndArray();
                if (it.Text != null)
                    writer.WriteString("text", it.Text);
                if (it.Tags is { Count: > 0 })
                {
                    writer.WritePropertyName("tags");
                    WriteStringArray(writer, it.Tags);
                }
                if (it.Palette is { Count: > 0 })
                {
                    writer.WritePropertyName("palette");
                    WriteStringArray(writer, it.Palette);
                }
                writer.WriteEndObject();
            }
            writer.WriteEndArray();

            // 3. bbox_coord_space  4. bbox_format
            writer.WriteString("bbox_coord_space", "abs_centralized");
            writer.WriteString("bbox_format", "yxyx");

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    static void WriteStringArray(Utf8JsonWriter writer, IReadOnlyList<string> values)
    {
        writer.WriteStartArray();
        for (var i = 0; i < values.Count; i++)
            writer.WriteStringValue(values[i]);
        writer.WriteEndArray();
    }

    readonly record struct ProjectedBox(
        int Y1, int X1, int Y2, int X2,
        double Wx1, double Wy1, double Wx2, double Wy2);

    readonly record struct PanelBox(int Index, double X1, double Y1, double X2, double Y2)
    {
        public double Area => (X2 - X1) * (Y2 - Y1);

        public double OverlapArea(double x1, double y1, double x2, double y2) =>
            Math.Max(0, Math.Min(X2, x2) - Math.Max(X1, x1))
            * Math.Max(0, Math.Min(Y2, y2) - Math.Max(Y1, y1));

        public bool Encloses(PanelBox other)
        {
            if (Area <= other.Area) return false;
            var ix = Math.Max(0, Math.Min(X2, other.X2) - Math.Max(X1, other.X1));
            var iy = Math.Max(0, Math.Min(Y2, other.Y2) - Math.Max(Y1, other.Y1));
            return ix * iy >= 0.9 * other.Area;
        }
    }

    static Dictionary<int, string> ComputeBreakoutPhrases(
        IReadOnlyList<MossLayoutItem> items,
        ProjectedBox[] projected,
        Dictionary<int, string> panelPhrase,
        IReadOnlyList<PanelBox> numbered)
    {
        var result = new Dictionary<int, string>();
        for (var idx = 0; idx < items.Count; idx++)
        {
            if (panelPhrase.ContainsKey(idx)) continue;
            var it = items[idx];
            if (it.Label == "text") continue;

            var b = projected[idx];
            var area = (b.Wx2 - b.Wx1) * (b.Wy2 - b.Wy1);
            if (area <= 0) continue;
            if (numbered.Any(p => p.OverlapArea(b.Wx1, b.Wy1, b.Wx2, b.Wy2) >= 0.9 * p.Area)) continue;

            var homeIdx = -1;
            var homeOverlap = 0.0;
            for (var i = 0; i < numbered.Count; i++)
            {
                var o = numbered[i].OverlapArea(b.Wx1, b.Wy1, b.Wx2, b.Wy2);
                if (o > homeOverlap)
                {
                    homeOverlap = o;
                    homeIdx = i;
                }
            }
            if (homeIdx < 0) continue;

            var home = numbered[homeIdx];
            var targets = new List<string>();
            for (var i = 0; i < numbered.Count; i++)
            {
                if (i == homeIdx) continue;
                var other = numbered[i];
                if (home.Encloses(other) || other.Encloses(home)) continue;
                if (other.OverlapArea(b.Wx1, b.Wy1, b.Wx2, b.Wy2) >= BreakoutMinShare * area)
                    targets.Add($"the PANEL {PanelWord(i)}");
            }

            if (targets.Count > 0)
                result[idx] = $"inside PANEL {PanelWord(homeIdx)} and broken out to {string.Join(" and ", targets)}";
        }
        return result;
    }

    /// <summary>阅读顺序（RTL）：行带自上而下，带内从右往左。</summary>
    static IEnumerable<PanelBox> ReadingOrder(IReadOnlyList<PanelBox> panels)
    {
        var bands = new List<List<PanelBox>>();
        foreach (var p in panels.OrderBy(p => p.Y1))
        {
            var band = bands.LastOrDefault(b =>
            {
                var top = b.Min(x => x.Y1);
                var bottom = b.Max(x => x.Y2);
                var overlap = Math.Min(bottom, p.Y2) - Math.Max(top, p.Y1);
                return overlap >= 0.5 * (p.Y2 - p.Y1);
            });
            if (band == null)
            {
                band = new List<PanelBox>();
                bands.Add(band);
            }
            band.Add(p);
        }
        return bands.SelectMany(b => b.OrderByDescending(x => x.X1));
    }

    /// <summary>几何方位句。铺满整页的格没有"上/下"可言，通高/通宽的格也只说另一个方向。</summary>
    static string PanelPosition(PanelBox p, bool inset, int canvasW, int canvasH)
    {
        var w = p.X2 - p.X1;
        var h = p.Y2 - p.Y1;
        var fullW = w >= canvasW * 0.85;
        var fullH = h >= canvasH * 0.85;
        if (fullW && fullH) return "the full-page panel filling the entire page";

        var vPos = p.Y1 <= canvasH * 0.12 ? "at the TOP" : p.Y2 >= canvasH * 0.88 ? "at the BOTTOM" : "in the middle row";
        var cx = (p.X1 + p.X2) / 2;
        var hPos = cx <= canvasW * 0.38 ? "on the LEFT" : cx >= canvasW * 0.62 ? "on the RIGHT" : "";
        var where = string.Join(" ", new[] { fullH ? "" : vPos, fullW ? "" : hPos }.Where(s => s.Length > 0));
        if (where.Length == 0) where = "in the middle";
        var kind = inset ? "small inset panel" : fullW ? "full-width panel" : fullH ? "full-height panel" : w >= h ? "wide panel" : "tall panel";
        return $"{(inset ? "a" : "the")} {kind} {where} of the page";
    }
}
