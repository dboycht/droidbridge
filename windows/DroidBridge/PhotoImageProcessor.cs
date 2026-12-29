using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DroidBridge.App;

/// <summary>JPEG 解码、EXIF 方向校正，并在 STA 线程写入剪贴板。</summary>
public static class PhotoImageProcessor
{
    public static async Task<(int Width, int Height)> CopyJpegToClipboardAsync(byte[] jpeg, CancellationToken cancellationToken)
    {
        var (bitmap, pngBytes, width, height) = await Task.Run(() => DecodeAndOrient(jpeg), cancellationToken)
            .ConfigureAwait(false);
        await SetClipboardAsync(bitmap, pngBytes).ConfigureAwait(false);
        return (width, height);
    }

    private static (BitmapSource Bitmap, byte[] PngBytes, int Width, int Height) DecodeAndOrient(byte[] jpeg)
    {
        using var stream = new MemoryStream(jpeg, writable: false);
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var frame = decoder.Frames[0];
        var orientation = ReadOrientation(frame);
        var oriented = ApplyOrientation(frame, orientation);
        oriented.Freeze();

        using var png = new MemoryStream();
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(oriented));
        encoder.Save(png);
        return (oriented, png.ToArray(), oriented.PixelWidth, oriented.PixelHeight);
    }

    private static ushort ReadOrientation(BitmapFrame frame)
    {
        if (frame.Metadata is not BitmapMetadata metadata)
        {
            return 1;
        }

        foreach (var query in new[] { "System.Photo.Orientation", "/app1/ifd/{ushort=274}" })
        {
            try
            {
                if (!metadata.ContainsQuery(query))
                {
                    continue;
                }

                var value = metadata.GetQuery(query);
                if (value is null)
                {
                    continue;
                }

                var number = Convert.ToUInt16(value, CultureInfo.InvariantCulture);
                if (number is >= 1 and <= 8)
                {
                    return number;
                }
            }
            catch (Exception)
            {
                // 元数据缺失或类型不符时按未旋转处理。
            }
        }

        return 1;
    }

    private static BitmapSource ApplyOrientation(BitmapSource source, ushort orientation)
    {
        Transform? transform = orientation switch
        {
            2 => new ScaleTransform(-1, 1),
            3 => new RotateTransform(180),
            4 => new ScaleTransform(1, -1),
            5 => Group(new RotateTransform(90), new ScaleTransform(-1, 1)),
            6 => new RotateTransform(90),
            7 => Group(new RotateTransform(270), new ScaleTransform(-1, 1)),
            8 => new RotateTransform(270),
            _ => null,
        };
        if (transform is null)
        {
            return source;
        }

        if (!transform.IsFrozen)
        {
            transform.Freeze();
        }

        return new TransformedBitmap(source, transform);
    }

    private static TransformGroup Group(Transform first, Transform second)
    {
        var group = new TransformGroup();
        group.Children.Add(first);
        group.Children.Add(second);
        return group;
    }

    private static async Task SetClipboardAsync(BitmapSource bitmap, byte[] pngBytes)
    {
        Exception? last = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                await Application.Current.Dispatcher.InvokeAsync(() =>
                {
                    var data = new DataObject();
                    data.SetImage(bitmap);
                    data.SetData("PNG", new MemoryStream(pngBytes, writable: false), false);
                    Clipboard.SetDataObject(data, true);
                });
                return;
            }
            catch (ExternalException ex)
            {
                last = ex;
                await Task.Delay(120).ConfigureAwait(false);
            }
        }

        throw new InvalidOperationException("剪贴板被其他程序占用", last);
    }
}
