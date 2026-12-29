namespace DroidBridge.Media;

/// <summary>把解码后的 NV12 帧按旋转/等比缩放/补黑边渲染到固定 1280×720 NV12 画幅，并生成预览 BGRA。</summary>
public static class Nv12Canvas
{
    public const int Width = 1280;
    public const int Height = 720;
    public const int FrameBytes = Width * Height * 3 / 2;
    public const int PreviewBytes = Width * Height * 4;

    public static void Clear(byte[] canvas)
    {
        if (canvas.Length < FrameBytes)
        {
            throw new ArgumentException("画幅缓冲区过小。", nameof(canvas));
        }

        Array.Fill(canvas, (byte)16, 0, Width * Height);
        Array.Fill(canvas, (byte)128, Width * Height, Width * Height / 2);
    }

    /// <summary>
    /// 将 srcWidth×srcHeight 的 NV12 源帧按顺时针 rotationTurns×90° 旋转后等比缩放、居中补黑边到画幅。
    /// </summary>
    public static void Render(byte[] source, int srcWidth, int srcHeight, int rotationTurns, byte[] canvas)
    {
        if (source.Length < srcWidth * srcHeight * 3 / 2)
        {
            throw new ArgumentException("源帧数据长度不足。", nameof(source));
        }

        Clear(canvas);
        var turns = ((rotationTurns % 4) + 4) % 4;
        var rotatedWidth = turns % 2 == 0 ? srcWidth : srcHeight;
        var rotatedHeight = turns % 2 == 0 ? srcHeight : srcWidth;
        var scale = Math.Min((double)Width / rotatedWidth, (double)Height / rotatedHeight);
        var destWidth = Math.Max(2, ((int)Math.Round(rotatedWidth * scale)) & ~1);
        var destHeight = Math.Max(2, ((int)Math.Round(rotatedHeight * scale)) & ~1);
        var offsetX = ((Width - destWidth) / 2) & ~1;
        var offsetY = ((Height - destHeight) / 2) & ~1;

        var srcYPlane = srcWidth * srcHeight;
        var dstYPlane = Width * Height;

        for (var dy = 0; dy < destHeight; dy++)
        {
            var ry = (int)((long)dy * rotatedHeight / destHeight);
            if (ry >= rotatedHeight)
            {
                ry = rotatedHeight - 1;
            }

            var dstRow = (offsetY + dy) * Width + offsetX;
            for (var dx = 0; dx < destWidth; dx++)
            {
                var rx = (int)((long)dx * rotatedWidth / destWidth);
                if (rx >= rotatedWidth)
                {
                    rx = rotatedWidth - 1;
                }

                MapInverse(rx, ry, turns, srcWidth, srcHeight, out var sx, out var sy);
                canvas[dstRow + dx] = source[sy * srcWidth + sx];
            }
        }

        var chromaWidth = destWidth / 2;
        var chromaHeight = destHeight / 2;
        for (var dy = 0; dy < chromaHeight; dy++)
        {
            var ry = (int)((long)(2 * dy) * rotatedHeight / destHeight);
            if (ry >= rotatedHeight)
            {
                ry = rotatedHeight - 2;
            }

            for (var dx = 0; dx < chromaWidth; dx++)
            {
                var rx = (int)((long)(2 * dx) * rotatedWidth / destWidth);
                if (rx >= rotatedWidth)
                {
                    rx = rotatedWidth - 2;
                }

                MapInverse(rx, ry, turns, srcWidth, srcHeight, out var sx, out var sy);
                var srcIndex = srcYPlane + (sy / 2) * srcWidth + (sx / 2) * 2;
                var dstIndex = dstYPlane + ((offsetY / 2) + dy) * Width + ((offsetX / 2) + dx) * 2;
                canvas[dstIndex] = source[srcIndex];
                canvas[dstIndex + 1] = source[srcIndex + 1];
            }
        }
    }

    private static void MapInverse(int rx, int ry, int turns, int srcWidth, int srcHeight, out int sx, out int sy)
    {
        switch (turns)
        {
            case 1:
                sx = ry;
                sy = srcHeight - 1 - rx;
                break;
            case 2:
                sx = srcWidth - 1 - rx;
                sy = srcHeight - 1 - ry;
                break;
            case 3:
                sx = srcWidth - 1 - ry;
                sy = rx;
                break;
            default:
                sx = rx;
                sy = ry;
                break;
        }
    }

    /// <summary>把 1280×720 NV12 画幅转换为 BGRA32 预览帧（BT.601 limited range）。</summary>
    public static void ToBgra32(byte[] canvas, byte[] bgra)
    {
        if (canvas.Length < FrameBytes || bgra.Length < PreviewBytes)
        {
            throw new ArgumentException("预览缓冲区过小。");
        }

        var yPlane = Width * Height;
        unsafe
        {
            fixed (byte* canvasPtr = canvas)
            fixed (byte* bgraPtr = bgra)
            {
                var yBase = canvasPtr;
                var uvBase = canvasPtr + yPlane;
                for (var y = 0; y < Height; y++)
                {
                    var rowY = yBase + y * Width;
                    var rowUv = uvBase + (y >> 1) * Width;
                    var rowDst = bgraPtr + y * Width * 4;
                    for (var x = 0; x < Width; x++)
                    {
                        int yv = rowY[x] - 16;
                        if (yv < 0)
                        {
                            yv = 0;
                        }

                        int u = rowUv[(x >> 1) * 2] - 128;
                        int v = rowUv[(x >> 1) * 2 + 1] - 128;
                        var c = 298 * yv + 128;
                        var r = (c + 409 * v) >> 8;
                        var g = (c - 100 * u - 208 * v) >> 8;
                        var b = (c + 516 * u) >> 8;
                        var dst = rowDst + x * 4;
                        dst[0] = (byte)(b < 0 ? 0 : b > 255 ? 255 : b);
                        dst[1] = (byte)(g < 0 ? 0 : g > 255 ? 255 : g);
                        dst[2] = (byte)(r < 0 ? 0 : r > 255 ? 255 : r);
                        dst[3] = 255;
                    }
                }
            }
        }
    }
}
