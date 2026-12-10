using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;

namespace SpritePipeline.Core.Agent;

/// <summary>
/// 截断 JSON 的保守修补：模型生成被切断（输出超限/手动中断）时，工具调用参数缺尾巴。
/// 只做「闭合」——补齐未闭合的引号与括号，不改任何已生成内容；结构错乱修不出来返回 null，
/// 由调用方降级（回放侧以 "{}" 顶位保格式，执行侧按参数错误处理）。
/// </summary>
public static class JsonRepair
{
    public static bool IsValid(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return false;
        try { JsonDocument.Parse(json); return true; }
        catch { return false; }
    }

    /// <summary>闭合被切断的 JSON：补未闭合的字符串引号、悬空转义、尾逗号、冒号后的值与括号栈。修不出合法 JSON 返回 null。</summary>
    public static string? CloseTruncated(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        if (IsValid(json)) return json;
        var head = json[0];
        if (head != '{' && head != '[') return null;

        var stack = new Stack<char>();
        var inString = false;
        var escaped = false;
        foreach (var ch in json)
        {
            if (inString)
            {
                if (escaped) escaped = false;
                else if (ch == '\\') escaped = true;
                else if (ch == '"') inString = false;
                continue;
            }
            switch (ch)
            {
                case '"': inString = true; break;
                case '{': stack.Push('}'); break;
                case '[': stack.Push(']'); break;
                case '}':
                case ']':
                    if (stack.Count == 0 || stack.Peek() != ch) return null; // 结构错乱不硬修
                    stack.Pop();
                    break;
            }
        }

        var sb = new StringBuilder(json);
        if (inString)
        {
            // 悬空转义（尾部单反斜杠）：先去掉再补引号，否则引号被转义、字符串仍不闭合
            if (escaped && sb.Length > 0 && sb[^1] == '\\') sb.Length--;
            sb.Append('"');
        }
        // 收尾悬空符号：冒号缺值补 null，尾逗号删掉（两步最多各一次，切断点不会更深）
        var text = sb.ToString().TrimEnd();
        if (text.EndsWith(':'))
            text += "null";
        else if (text.EndsWith(','))
            text = text[..^1];
        sb = new StringBuilder(text);
        while (stack.Count > 0) sb.Append(stack.Pop());

        var repaired = sb.ToString();
        return IsValid(repaired) ? repaired : null;
    }
}
