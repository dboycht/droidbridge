using System.Text;

namespace DroidBridge.Core;

/// <summary>
/// 按字节从流中读取以 LF 结尾的 UTF-8 行：容许 CRLF、拆包与连续多行，
/// 每行（含可选 CR，不含 LF）最多 4096 字节。
/// </summary>
public sealed class JsonLineReader(Stream stream)
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly byte[] _readBuffer = new byte[8192];
    private readonly byte[] _line = new byte[ControlProtocol.MaxLineBytes + 1];
    private int _start;
    private int _end;
    private int _lineLength;

    /// <summary>返回下一行文本；流在行边界处 EOF 返回 null。超长或非法 UTF-8 抛 ControlProtocolException。</summary>
    public async Task<string?> ReadLineAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            if (_start < _end)
            {
                var lf = Array.IndexOf(_readBuffer, (byte)'\n', _start, _end - _start);
                if (lf >= 0)
                {
                    Append(_readBuffer, _start, lf - _start);
                    _start = lf + 1;
                    return TakeLine();
                }

                Append(_readBuffer, _start, _end - _start);
                _start = _end = 0;
            }

            var read = await stream.ReadAsync(_readBuffer.AsMemory(0, _readBuffer.Length), cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
            {
                if (_lineLength > 0)
                {
                    throw new ControlProtocolException("连接关闭前存在未换行的残留数据");
                }

                return null;
            }

            _start = 0;
            _end = read;
        }
    }

    private void Append(byte[] source, int offset, int count)
    {
        if (_lineLength + count > ControlProtocol.MaxLineBytes)
        {
            throw new ControlProtocolException("消息行超过 4096 字节");
        }

        Buffer.BlockCopy(source, offset, _line, _lineLength, count);
        _lineLength += count;
    }

    private string TakeLine()
    {
        var length = _lineLength;
        _lineLength = 0;
        if (length > 0 && _line[length - 1] == (byte)'\r')
        {
            length--;
        }

        try
        {
            return StrictUtf8.GetString(_line, 0, length);
        }
        catch (DecoderFallbackException ex)
        {
            throw new ControlProtocolException("消息不是合法 UTF-8", ex);
        }
    }
}
