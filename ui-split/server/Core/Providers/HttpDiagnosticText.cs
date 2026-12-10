using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace SpritePipeline.Core.Providers;

/// <summary>网络诊断只暴露端点，不暴露 URL 的账号、路径、查询参数或已知凭证。</summary>
internal sealed class HttpDiagnosticText
{
    readonly List<string> _secrets = new();
    static readonly Regex Url = new(@"\b(?:https?|socks\d?)://[^\s\""'<>]+", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public HttpDiagnosticText(string apiKey, params Uri?[] addresses)
    {
        AddSecret(apiKey);
        foreach (var uri in addresses)
        {
            if (uri == null || string.IsNullOrEmpty(uri.UserInfo)) continue;
            AddSecret(uri.UserInfo);
            foreach (var part in uri.UserInfo.Split(':'))
            {
                AddSecret(part);
                AddSecret(Uri.UnescapeDataString(part));
            }
        }
        _secrets.Sort((a, b) => b.Length.CompareTo(a.Length));
    }

    void AddSecret(string value) { if (!string.IsNullOrEmpty(value)) _secrets.Add(value); }

    // 原始响应保留正文和普通 URL，只清除已知凭证；不改变返回给业务的 Raw。
    public string RedactSecrets(string text)
    {
        foreach (var secret in _secrets) text = text.Replace(secret, "[REDACTED]", StringComparison.Ordinal);
        return text;
    }

    public string Diagnostic(string text) => RedactSecrets(Url.Replace(text, match => Endpoint(match.Value)));

    public static string Endpoint(string? address) => Uri.TryCreate(address, UriKind.Absolute, out var uri)
        ? Endpoint(uri) : "invalid-or-unspecified";

    public static string Endpoint(Uri uri) => uri.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped);

    /// <summary>.NET Socket ConnectStart 给 SocketAddress 文本；解码实际尝试的 IP:port，不另做 DNS 探测。</summary>
    public static string SocketPeer(string address)
    {
        try
        {
            var parts = address.Split(':', 3);
            if (parts.Length != 3 || !Enum.TryParse<AddressFamily>(parts[0], out var family)
                || family is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)
                || !int.TryParse(parts[1], out var size) || size < 8 || size > 128) return "unavailable";
            var bytes = parts[2].Trim('{', '}').Split(',');
            if (bytes.Length != size - 2) return "unavailable";
            var socketAddress = new SocketAddress(family, size);
            for (var i = 0; i < bytes.Length; i++) socketAddress[i + 2] = byte.Parse(bytes[i]);
            var prototype = new IPEndPoint(family == AddressFamily.InterNetwork ? IPAddress.Any : IPAddress.IPv6Any, 0);
            var endpoint = (IPEndPoint)prototype.Create(socketAddress);
            if (endpoint.Address.IsIPv4MappedToIPv6) endpoint = new IPEndPoint(endpoint.Address.MapToIPv4(), endpoint.Port);
            return endpoint.ToString();
        }
        catch { return "unavailable"; } // 诊断不能改变请求的成败。
    }
}
