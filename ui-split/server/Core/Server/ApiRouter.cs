using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace SpritePipeline.Core.Server;

/// <summary>
/// /api/* 路由表。按 (method, path) 精确匹配分发到 handler。不知道任何业务逻辑。
/// </summary>
public sealed class ApiRouter
{
    readonly Dictionary<(string method, string path), ApiHandler> _routes = new();

    public void MapGet(string path, ApiHandler h) => Map("GET", path, h);
    public void MapPost(string path, ApiHandler h) => Map("POST", path, h);
    public void MapPut(string path, ApiHandler h) => Map("PUT", path, h);
    public void MapDelete(string path, ApiHandler h) => Map("DELETE", path, h);

    public void Map(string method, string path, ApiHandler h)
    {
        method = method.ToUpperInvariant();
        if (_routes.ContainsKey((method, path)))
            throw new InvalidOperationException($"route already registered: {method} {path}");
        _routes[(method, path)] = h;
    }

    /// <summary>分发请求。未命中返回 null(由调用方决定 404 兜底)。</summary>
    public async Task<ApiResponse?> DispatchAsync(ApiRequest req, CancellationToken ct)
    {
        var key = (req.Method.ToUpperInvariant(), req.Path);
        if (_routes.TryGetValue(key, out var h))
            return await h(req, ct);
        return null;
    }
}
