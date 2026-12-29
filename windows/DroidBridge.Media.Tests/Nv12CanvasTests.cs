using DroidBridge.Media;
using Xunit;

namespace DroidBridge.Media.Tests;

public class Nv12CanvasTests
{
    private static byte[] MakeSource(int width, int height, Func<int, int, byte> luma)
    {
        var data = new byte[width * height * 3 / 2];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                data[y * width + x] = luma(x, y);
            }
        }

        for (var i = width * height; i < data.Length; i++)
        {
            data[i] = 128;
        }

        return data;
    }

    private static byte LumaAtCanvas(byte[] canvas, int x, int y) => canvas[y * Nv12Canvas.Width + x];

    [Fact]
    public void Render_landscape_rotates_zero_fits_width_with_vertical_letterbox()
    {
        var source = MakeSource(4, 2, (x, y) => (byte)(100 + y * 4 + x));
        var canvas = new byte[Nv12Canvas.FrameBytes];

        Nv12Canvas.Render(source, 4, 2, 0, canvas);

        Assert.Equal((byte)16, LumaAtCanvas(canvas, 0, 0));
        Assert.Equal((byte)100, LumaAtCanvas(canvas, 0, 40));
        Assert.Equal((byte)107, LumaAtCanvas(canvas, Nv12Canvas.Width - 1, 40 + 359));
        Assert.Equal((byte)107, LumaAtCanvas(canvas, Nv12Canvas.Width - 1, 40 + 360));
        Assert.Equal((byte)16, LumaAtCanvas(canvas, 0, Nv12Canvas.Height - 1));
        Assert.Equal((byte)128, canvas[Nv12Canvas.Width * Nv12Canvas.Height]);
    }

    [Fact]
    public void Render_rotates_ninety_degrees_clockwise_and_swaps_dimensions()
    {
        var source = MakeSource(4, 2, (x, y) => (byte)(10 + y * 4 + x));
        var canvas = new byte[Nv12Canvas.FrameBytes];

        Nv12Canvas.Render(source, 4, 2, 1, canvas);

        // 旋转后为 2x4，等比缩放到 720 高：宽 360，水平居中 offsetX=460
        Assert.Equal((byte)16, LumaAtCanvas(canvas, 459, 100));
        // 源 (0,0)=10 顺时针旋转 90° 后到右上角
        Assert.Equal((byte)10, LumaAtCanvas(canvas, 460 + 359, 0));
        // 源 (3,0)=13 到右下角
        Assert.Equal((byte)13, LumaAtCanvas(canvas, 460 + 359, 719));
        // 源 (0,1)=14 到左上角
        Assert.Equal((byte)14, LumaAtCanvas(canvas, 460, 0));
        // 源 (3,1)=17 到左下角
        Assert.Equal((byte)17, LumaAtCanvas(canvas, 460, 719));
        Assert.Equal((byte)16, LumaAtCanvas(canvas, 460 + 360, 360));
    }

    [Fact]
    public void ToBgra32_maps_black_and_white_and_sets_alpha()
    {
        var canvas = new byte[Nv12Canvas.FrameBytes];
        Nv12Canvas.Clear(canvas);
        var bgra = new byte[Nv12Canvas.PreviewBytes];

        Nv12Canvas.ToBgra32(canvas, bgra);

        Assert.Equal([0, 0, 0, 255], bgra[..4]);

        // 设置第一个像素 Y=235 且 UV=128 得到接近白
        canvas[0] = 235;
        Array.Fill(canvas, (byte)128, Nv12Canvas.Width * Nv12Canvas.Height, Nv12Canvas.Width * Nv12Canvas.Height / 2);
        Nv12Canvas.ToBgra32(canvas, bgra);
        Assert.True(bgra[0] > 240 && bgra[1] > 240 && bgra[2] > 240);
        Assert.Equal(255, bgra[3]);
    }

    [Fact]
    public void Render_rejects_too_small_source()
    {
        var canvas = new byte[Nv12Canvas.FrameBytes];
        Assert.Throws<ArgumentException>(() => Nv12Canvas.Render(new byte[10], 4, 2, 0, canvas));
    }
}
