using System;

namespace SpritePipeline.Core.Gen;

/// <summary>
/// 图片头部尺寸嗅探：只读头部字节即可拿到原图宽高（PNG/JPEG/WEBP/GIF），不需要完整文件。
/// 拆 UI 的开工尺寸、草稿种子尺寸都从这里读（仓库唯一读尺寸入口）。
/// </summary>
internal static class ImageDims
{
    /// <summary>头部读取档位：先读小头（PNG/GIF/WEBP 与多数 JPEG 够用），不够再读大头（带大段 EXIF/ICC 的 JPEG）。</summary>
    static readonly int[] HeaderProbeBytes = { 64 * 1024, 1024 * 1024 };

    /// <summary>
    /// 从磁盘文件读尺寸：只读头部，不读整张。返回 (宽, 高, 文件字节数)；
    /// 头部档位内解析不出（格式不认 / SOF 在更后面）或读盘失败返回 null，调用方回落整文件解析。
    /// </summary>
    internal static (int W, int H, long Bytes)? TryReadFile(string path)
    {
        try
        {
            using var stream = new System.IO.FileStream(
                path, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.Read);
            var length = stream.Length;
            foreach (var probe in HeaderProbeBytes)
            {
                var want = (int)Math.Min(probe, length);
                var buffer = new byte[want];
                stream.Position = 0;
                var read = 0;
                while (read < want)
                {
                    var n = stream.Read(buffer, read, want - read);
                    if (n <= 0) break;
                    read += n;
                }
                if (TryRead(buffer.AsSpan(0, read)) is { } dims) return (dims.W, dims.H, length);
                if (want >= length) break; // 整个文件都读过了，再大的档位也不会有新结果
            }
            return null;
        }
        catch (System.IO.IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    /// <summary>解析成功返回 (W,H)；格式不认或头部畸形返回 null。</summary>
    internal static (int W, int H)? TryRead(ReadOnlySpan<byte> header)
    {
        // PNG：8 字节签名 + IHDR，宽/高在 16-24 大端
        if (header.Length >= 24
            && header[0] == 0x89 && header[1] == 0x50 && header[2] == 0x4E && header[3] == 0x47
            && header[4] == 0x0D && header[5] == 0x0A && header[6] == 0x1A && header[7] == 0x0A)
        {
            var w = Be32(header, 16);
            var h = Be32(header, 20);
            return Valid(w, h) ? (w, h) : null;
        }

        // GIF："GIF8" + 逻辑屏幕宽/高在 6-10 小端
        if (header.Length >= 10
            && header[0] == (byte)'G' && header[1] == (byte)'I' && header[2] == (byte)'F' && header[3] == (byte)'8')
        {
            var w = header[6] | (header[7] << 8);
            var h = header[8] | (header[9] << 8);
            return Valid(w, h) ? (w, h) : null;
        }

        // JPEG：FFD8 起手，扫描段标记找 SOF0-15
        if (header.Length >= 4 && header[0] == 0xFF && header[1] == 0xD8 && header[2] == 0xFF)
            return TryReadJpeg(header);

        // WEBP：RIFF....WEBP + VP8X / VP8（有损）/ VP8L（无损）
        if (header.Length >= 16
            && header[0] == (byte)'R' && header[1] == (byte)'I' && header[2] == (byte)'F' && header[3] == (byte)'F'
            && header[8] == (byte)'W' && header[9] == (byte)'E' && header[10] == (byte)'B' && header[11] == (byte)'P')
            return TryReadWebp(header);

        return null;
    }

    /// <summary>JPEG：逐段扫描，SOF 段（C0-CF，排除 DHT=C4/JPG=C8/DAC=CC）内 1 字节精度后是高/宽大端。</summary>
    static (int W, int H)? TryReadJpeg(ReadOnlySpan<byte> header)
    {
        var pos = 2; // 跳过 FFD8
        while (pos + 3 < header.Length)
        {
            if (header[pos] != 0xFF)
            {
                pos++;
                continue;
            }
            var marker = header[pos + 1];
            // 无长度段：SOI=D8 / RSTn=D0-D7 / TEM=01
            if (marker == 0xD8 || marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7))
            {
                pos += 2;
                continue;
            }
            var segLen = (header[pos + 2] << 8) | header[pos + 3];
            if (segLen < 2) return null;
            var isSof = marker >= 0xC0 && marker <= 0xCF && marker != 0xC4 && marker != 0xC8 && marker != 0xCC;
            if (isSof)
            {
                if (pos + 9 > header.Length) return null;
                var h = (header[pos + 5] << 8) | header[pos + 6];
                var w = (header[pos + 7] << 8) | header[pos + 8];
                return Valid(w, h) ? (w, h) : null;
            }
            pos += 2 + segLen;
        }
        return null;
    }

    static (int W, int H)? TryReadWebp(ReadOnlySpan<byte> header)
    {
        // VP8X（扩展容器）：画布宽/高减 1 存 24-30，24bit 小端
        if (header.Length >= 30
            && header[12] == (byte)'V' && header[13] == (byte)'P' && header[14] == (byte)'8' && header[15] == (byte)'X')
        {
            var w = 1 + Le24(header, 24);
            var h = 1 + Le24(header, 27);
            return Valid(w, h) ? (w, h) : null;
        }

        // VP8（有损）：帧头在 20 起，起始码 9D 01 2A 后宽/高 14bit 小端
        if (header.Length >= 30
            && header[12] == (byte)'V' && header[13] == (byte)'P' && header[14] == (byte)'8' && header[15] == (byte)' ')
        {
            if (header[23] != 0x9D || header[24] != 0x01 || header[25] != 0x2A) return null;
            var w = (header[26] | (header[27] << 8)) & 0x3FFF;
            var h = (header[28] | (header[29] << 8)) & 0x3FFF;
            return Valid(w, h) ? (w, h) : null;
        }

        // VP8L（无损）：0x2F 签名后 4 字节打包 14bit 宽/高减 1
        if (header.Length >= 25
            && header[12] == (byte)'V' && header[13] == (byte)'P' && header[14] == (byte)'8' && header[15] == (byte)'L')
        {
            if (header[20] != 0x2F) return null;
            var w = 1 + (((header[22] & 0x3F) << 8) | header[21]);
            var h = 1 + (((header[24] & 0x0F) << 10) | (header[23] << 2) | ((header[22] & 0xC0) >> 6));
            return Valid(w, h) ? (w, h) : null;
        }

        return null;
    }

    static int Be32(ReadOnlySpan<byte> b, int at)
        => (b[at] << 24) | (b[at + 1] << 16) | (b[at + 2] << 8) | b[at + 3];

    static int Le24(ReadOnlySpan<byte> b, int at)
        => b[at] | (b[at + 1] << 8) | (b[at + 2] << 16);

    static bool Valid(int w, int h) => w > 0 && h > 0;
}
