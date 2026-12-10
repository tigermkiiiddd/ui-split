using System.Globalization;
using System.Text.Json;

namespace SpritePipeline.Core.Providers;

/// <summary>从 RunningHub 轮询 JSON 里抠本任务消耗（有字段就填，没有就空）。</summary>
internal static class RunningHubCost
{
    internal const string UnitCoins = "coins";

    /// <summary>
    /// 兼容几种常见形状：根级 consumeCoins、usage.consumeCoins、results[].consumeCoins（求和）。
    /// 数值可能是 number 或 string。
    /// </summary>
    internal static (decimal? Amount, string? Unit) TryRead(JsonElement root)
    {
        if (TryDecimal(root, "consumeCoins", out var coins))
            return (coins, UnitCoins);

        if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object
            && TryDecimal(usage, "consumeCoins", out coins))
            return (coins, UnitCoins);

        if (root.TryGetProperty("results", out var results) && results.ValueKind == JsonValueKind.Array)
        {
            decimal sum = 0;
            var any = false;
            foreach (var item in results.EnumerateArray())
            {
                if (!TryDecimal(item, "consumeCoins", out var c)) continue;
                sum += c;
                any = true;
            }
            if (any) return (sum, UnitCoins);
        }

        return (null, null);
    }

    static bool TryDecimal(JsonElement el, string name, out decimal value)
    {
        value = 0;
        if (!el.TryGetProperty(name, out var p)) return false;
        if (p.ValueKind == JsonValueKind.Number && p.TryGetDecimal(out value)) return true;
        if (p.ValueKind == JsonValueKind.String
            && decimal.TryParse(p.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out value))
            return true;
        return false;
    }
}
