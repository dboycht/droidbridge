using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace DroidBridge.Core;

public readonly record struct MirrorPixelSize(int Width, int Height)
{
    public MirrorPixelSize Transposed => new(Height, Width);

    public override string ToString() => $"{Width} × {Height}";
}

public sealed record ScrcpyDiagnosticsSnapshot(
    MirrorPixelSize? AndroidSize, MirrorPixelSize? VideoSize, MirrorPixelSize? RenderSize,
    int? RenderFps, int? SkippedFrames, bool OperationFormatKnown, IReadOnlyList<string> Operations);

/// <summary>Reads scrcpy 5.2 session headers and SDK control message types without retaining their payloads.</summary>
internal sealed partial class ScrcpyDiagnostics
{
    private readonly object _gate = new();
    private readonly Queue<string> _operations = new();
    private readonly byte[] _videoHeader = new byte[12];
    private readonly byte[] _controlHeader = new byte[14];
    private uint _videoRemaining = 64; // Device name, followed by the video codec ID.
    private uint _controlRemaining;
    private int _videoHeaderLength;
    private int _controlHeaderLength;
    private bool _videoCodecRead;
    private bool _videoFormatKnown = true;
    private bool _controlFormatKnown = true;
    private long _lastDragAt;
    private long _lastFpsAt;
    private MirrorPixelSize? _androidSize;
    private MirrorPixelSize? _videoSize;
    private bool _clientRotated;
    private int _fps;
    private int _skipped;

    public void SetAndroidDisplaySize(string output)
    {
        MirrorPixelSize? physical = null;
        MirrorPixelSize? overridden = null;
        foreach (Match match in DisplaySizePattern().Matches(output))
        {
            if (ParseSize(match) is not { } size)
            {
                continue;
            }

            if (match.Groups["kind"].Value == "Override")
            {
                overridden = size;
            }
            else
            {
                physical = size;
            }
        }

        lock (_gate)
        {
            _androidSize = overridden ?? physical;
        }
    }

    public void ObserveVideo(ReadOnlyMemory<byte> data)
    {
        var bytes = data.Span;
        while (_videoFormatKnown && !bytes.IsEmpty)
        {
            Skip(ref bytes, ref _videoRemaining);
            if (bytes.IsEmpty)
            {
                return;
            }

            var headerLength = _videoCodecRead ? 12 : 4;
            if (!ReadHeader(ref bytes, _videoHeader, ref _videoHeaderLength, headerLength))
            {
                return;
            }

            if (!_videoCodecRead)
            {
                _videoCodecRead = true;
                _videoFormatKnown = _videoHeader.AsSpan(0, 4).SequenceEqual("h264"u8);
            }
            else if ((_videoHeader[0] & 0x80) != 0)
            {
                var width = BinaryPrimitives.ReadUInt32BigEndian(_videoHeader.AsSpan(4));
                var height = BinaryPrimitives.ReadUInt32BigEndian(_videoHeader.AsSpan(8));
                _videoFormatKnown = width is > 0 and <= ushort.MaxValue && height is > 0 and <= ushort.MaxValue;
                if (_videoFormatKnown)
                {
                    lock (_gate)
                    {
                        _videoSize = new((int)width, (int)height);
                    }
                }
            }
            else
            {
                // The first header must be a session. Older wire formats start with raw dimensions.
                _videoFormatKnown = _videoSize is not null;
                _videoRemaining = BinaryPrimitives.ReadUInt32BigEndian(_videoHeader.AsSpan(8));
            }

            _videoHeaderLength = 0;
        }
    }

    public void ObserveControl(ReadOnlyMemory<byte> data)
    {
        var bytes = data.Span;
        while (Volatile.Read(ref _controlFormatKnown) && !bytes.IsEmpty)
        {
            Skip(ref bytes, ref _controlRemaining);
            if (bytes.IsEmpty)
            {
                return;
            }

            if (_controlHeaderLength == 0)
            {
                ReadHeader(ref bytes, _controlHeader, ref _controlHeaderLength, 1);
            }

            var type = _controlHeader[0];
            var (headerLength, messageLength) = type switch
            {
                0 => (2, 14), // Android keycode
                1 => (5, 0),  // UTF-8 text, length at the end of the header
                2 => (2, 32), // touch
                3 => (1, 21), // scroll
                4 or 8 or 10 or 18 => (2, 2),
                5 or 6 or 7 or 11 or 15 or 17 or 19 or 20 => (1, 1),
                9 => (14, 0), // clipboard
                16 => (2, 0), // app launch, one-byte name length
                21 => (1, 5),
                22 => (5, 0), // file scan, four-byte path length
                _ => (0, 0),  // Unknown framing or non-SDK input mode.
            };

            if (headerLength == 0)
            {
                Volatile.Write(ref _controlFormatKnown, false);
                return;
            }

            if (!ReadHeader(ref bytes, _controlHeader, ref _controlHeaderLength, headerLength))
            {
                return;
            }

            _controlRemaining = messageLength != 0
                ? (uint)(messageLength - headerLength)
                : type == 16 ? _controlHeader[1]
                    : BinaryPrimitives.ReadUInt32BigEndian(_controlHeader.AsSpan(headerLength - 4));
            if (_controlRemaining > 256 * 1024)
            {
                Volatile.Write(ref _controlFormatKnown, false);
                return;
            }

            RecordOperation(type, _controlHeader[1]);
            _controlHeaderLength = 0;
        }
    }

    public void ObserveLog(string line)
    {
        var fps = FpsPattern().Match(line);
        if (fps.Success && int.TryParse(fps.Groups["fps"].Value, out var rendered))
        {
            int.TryParse(fps.Groups["skipped"].Value, out var skipped);
            lock (_gate)
            {
                _fps = rendered;
                _skipped = skipped;
                _lastFpsAt = Stopwatch.GetTimestamp();
            }
        }

        var orientation = OrientationPattern().Match(line);
        if (orientation.Success)
        {
            lock (_gate)
            {
                _clientRotated = orientation.Groups["angle"].Value is "90" or "270";
            }
        }
    }

    public ScrcpyDiagnosticsSnapshot GetSnapshot()
    {
        lock (_gate)
        {
            var fresh = _lastFpsAt != 0 && Stopwatch.GetElapsedTime(_lastFpsAt) < TimeSpan.FromSeconds(3);
            var renderSize = _clientRotated ? _videoSize?.Transposed : _videoSize;
            return new(_androidSize, _videoSize, renderSize, fresh ? _fps : null, fresh ? _skipped : null,
                Volatile.Read(ref _controlFormatKnown), _operations.ToArray());
        }
    }

    private void RecordOperation(byte type, byte action)
    {
        var label = type switch
        {
            0 when action == 0 => "键盘按下",
            1 => "文本输入",
            2 when action == 0 => "鼠标按下",
            2 when action == 1 => "鼠标抬起",
            2 when action == 2 && ShouldRecordDrag() => "鼠标拖动",
            3 => "鼠标滚轮",
            4 when action == 0 => "返回 / 唤醒屏幕",
            5 => "展开通知栏",
            6 => "展开快捷设置",
            7 => "收起面板",
            8 => "读取剪贴板",
            9 => "同步剪贴板",
            10 => "切换屏幕电源",
            11 => "旋转设备",
            16 => "打开应用",
            17 => "重启视频编码",
            _ => null,
        };
        if (label is null)
        {
            return;
        }

        lock (_gate)
        {
            if (_operations.Count >= 40)
            {
                _operations.Dequeue();
            }

            _operations.Enqueue($"{DateTime.Now:HH:mm:ss.fff}  {label}");
        }
    }

    private bool ShouldRecordDrag()
    {
        if (_lastDragAt != 0 && Stopwatch.GetElapsedTime(_lastDragAt) < TimeSpan.FromMilliseconds(250))
        {
            return false;
        }

        _lastDragAt = Stopwatch.GetTimestamp();
        return true;
    }

    private static void Skip(ref ReadOnlySpan<byte> bytes, ref uint remaining)
    {
        var count = (int)Math.Min((uint)bytes.Length, remaining);
        remaining -= (uint)count;
        bytes = bytes[count..];
    }

    private static bool ReadHeader(ref ReadOnlySpan<byte> bytes, byte[] header, ref int used, int length)
    {
        var count = Math.Min(bytes.Length, length - used);
        bytes[..count].CopyTo(header.AsSpan(used));
        used += count;
        bytes = bytes[count..];
        return used == length;
    }

    private static MirrorPixelSize? ParseSize(Match match) =>
        int.TryParse(match.Groups["width"].Value, out var width) && width > 0
        && int.TryParse(match.Groups["height"].Value, out var height) && height > 0
            ? new(width, height)
            : null;

    [GeneratedRegex(@"(?m)^(?<kind>Physical|Override) size:\s*(?<width>[0-9]+)x(?<height>[0-9]+)\s*$")]
    private static partial Regex DisplaySizePattern();

    [GeneratedRegex(@"^INFO: (?<fps>[0-9]+) fps(?: \(\+(?<skipped>[0-9]+) frames skipped\))?$")]
    private static partial Regex FpsPattern();

    [GeneratedRegex(@"^INFO: Display orientation set to (?:flip)?(?<angle>0|90|180|270)$")]
    private static partial Regex OrientationPattern();
}
