using System.Text;
using DroidBridge.Core;
using Xunit;

namespace DroidBridge.Core.Tests;

public class ControlMessagesTests
{
    [Fact]
    public void Hello_matches_protocol_example()
    {
        Assert.Equal("{\"type\":\"hello\",\"v\":1,\"app\":\"1.0.1\"}", ControlMessages.Hello("1.0.1"));
    }

    [Fact]
    public void Ping_matches_protocol_example()
    {
        Assert.Equal("{\"type\":\"ping\",\"id\":1}", ControlMessages.Ping(1));
    }

    [Fact]
    public void Parses_welcome_with_unknown_field_ignored()
    {
        var message = Assert.IsType<WelcomeMessage>(
            ControlMessages.Parse("{\"type\":\"welcome\",\"v\":1,\"app\":\"1.0.1\",\"future\":true}"));
        Assert.Equal(1, message.Version);
        Assert.Equal("1.0.1", message.App);
    }

    [Fact]
    public void Parses_pong_and_error()
    {
        var pong = Assert.IsType<PongMessage>(ControlMessages.Parse("{\"type\":\"pong\",\"id\":42}"));
        Assert.Equal(42, pong.Id);

        var error = Assert.IsType<ErrorMessage>(ControlMessages.Parse("{\"type\":\"error\",\"code\":\"busy\"}"));
        Assert.Equal("busy", error.Code);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{\"type\":\"hello\",\"v\":1,\"app\":\"1.0.1\"}")]
    [InlineData("{\"type\":\"welcome\",\"v\":2,\"app\":\"1.0.1\"}")]
    [InlineData("{\"type\":\"welcome\",\"v\":\"1\",\"app\":\"1.0.1\"}")]
    [InlineData("{\"type\":\"welcome\",\"v\":1}")]
    [InlineData("{\"type\":\"welcome\",\"v\":1,\"app\":\" \"}")]
    [InlineData("{\"type\":\"pong\"}")]
    [InlineData("{\"type\":\"pong\",\"id\":0}")]
    [InlineData("{\"type\":\"pong\",\"id\":1.5}")]
    [InlineData("{\"type\":\"pong\",\"id\":\"1\"}")]
    [InlineData("{\"type\":\"error\"}")]
    [InlineData("{\"type\":\"welcome\",\"v\":1,\"type\":\"welcome\",\"app\":\"1.0.1\"}")]
    public void Rejects_invalid_or_unexpected_messages(string line)
    {
        Assert.Throws<ControlProtocolException>(() => ControlMessages.Parse(line));
    }
}

public class JsonLineReaderTests
{
    [Fact]
    public async Task Reads_split_and_coalesced_lines_with_crlf()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("{\"a\":1}\r\n{\"b\":2}\n{\"c\":3}\n"));
        var reader = new JsonLineReader(stream);

        Assert.Equal("{\"a\":1}", await reader.ReadLineAsync(CancellationToken.None));
        Assert.Equal("{\"b\":2}", await reader.ReadLineAsync(CancellationToken.None));
        Assert.Equal("{\"c\":3}", await reader.ReadLineAsync(CancellationToken.None));
        Assert.Null(await reader.ReadLineAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Reads_trickled_bytes_one_at_a_time()
    {
        var text = "{\"type\":\"pong\",\"id\":7}\n";
        using var stream = new TrickleStream(Encoding.UTF8.GetBytes(text));
        var reader = new JsonLineReader(stream);
        Assert.Equal("{\"type\":\"pong\",\"id\":7}", await reader.ReadLineAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Accepts_line_of_exact_max_bytes_with_crlf()
    {
        var payload = new string('a', ControlProtocol.MaxLineBytes - 1) + "\r\n";
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(payload));
        var reader = new JsonLineReader(stream);

        var line = await reader.ReadLineAsync(CancellationToken.None);
        Assert.NotNull(line);
        Assert.Equal(ControlProtocol.MaxLineBytes - 1, line!.Length);
    }

    [Fact]
    public async Task Rejects_line_longer_than_max_bytes()
    {
        var payload = new string('a', ControlProtocol.MaxLineBytes + 1) + "\n";
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(payload));
        var reader = new JsonLineReader(stream);

        await Assert.ThrowsAsync<ControlProtocolException>(() => reader.ReadLineAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Rejects_invalid_utf8()
    {
        using var stream = new MemoryStream([0xFF, 0xFE, (byte)'\n']);
        var reader = new JsonLineReader(stream);
        await Assert.ThrowsAsync<ControlProtocolException>(() => reader.ReadLineAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Rejects_trailing_partial_line_without_lf()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("{\"a\":1}"));
        var reader = new JsonLineReader(stream);
        await Assert.ThrowsAsync<ControlProtocolException>(() => reader.ReadLineAsync(CancellationToken.None));
    }

    private sealed class TrickleStream(byte[] data) : Stream
    {
        private int _position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => data.Length;

        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_position >= data.Length)
            {
                return 0;
            }

            buffer[offset] = data[_position++];
            return 1;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position >= data.Length)
            {
                return ValueTask.FromResult(0);
            }

            buffer.Span[0] = data[_position++];
            return ValueTask.FromResult(1);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
