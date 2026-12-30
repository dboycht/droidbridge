namespace DroidBridge.Media;

internal static class VirtualCameraTestPattern
{
    private static readonly byte[] Y = [235, 210, 170, 145, 106, 81, 41, 16];
    private static readonly byte[] U = [128, 16, 166, 54, 202, 90, 240, 128];
    private static readonly byte[] V = [128, 146, 16, 34, 222, 240, 110, 128];
    private const int BarWidth = Nv12Canvas.Width / 8;

    internal static void Fill(Span<byte> frame, int phase)
    {
        for (var bar = 0; bar < Y.Length; bar++)
        {
            var color = (bar + phase) % Y.Length;
            frame.Slice(bar * BarWidth, BarWidth).Fill(Y[color]);
            var uv = frame.Slice(Nv12Canvas.Width * Nv12Canvas.Height + bar * BarWidth, BarWidth);
            for (var x = 0; x < uv.Length; x += 2)
            {
                uv[x] = U[color];
                uv[x + 1] = V[color];
            }
        }

        var lumaBytes = Nv12Canvas.Width * Nv12Canvas.Height;
        for (var row = Nv12Canvas.Width; row < lumaBytes; row += Nv12Canvas.Width)
        {
            frame[..Nv12Canvas.Width].CopyTo(frame[row..]);
        }
        for (var row = lumaBytes + Nv12Canvas.Width; row < Nv12Canvas.FrameBytes; row += Nv12Canvas.Width)
        {
            frame.Slice(lumaBytes, Nv12Canvas.Width).CopyTo(frame[row..]);
        }
    }

    internal static int Identify(ReadOnlySpan<byte> lumaRow)
    {
        if (lumaRow.Length < Nv12Canvas.Width)
        {
            return -1;
        }

        for (var phase = 0; phase < Y.Length; phase++)
        {
            var matches = true;
            for (var bar = 0; bar < Y.Length; bar++)
            {
                if (Math.Abs(lumaRow[bar * BarWidth + BarWidth / 2] - Y[(bar + phase) % Y.Length]) > 3)
                {
                    matches = false;
                    break;
                }
            }
            if (matches)
            {
                return phase;
            }
        }

        return -1;
    }
}
