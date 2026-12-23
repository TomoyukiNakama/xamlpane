using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace XamlPane.Previewer.Wire
{
    /// <summary>
    /// Message kinds of xamlpane' own preview protocol, spoken over a named pipe between the IDE
    /// (<see cref="XamlPane.Previewer.PreviewerSession"/>) and XamlPane.PreviewHost. This file is compiled into both.
    /// A message is <c>[int32 body length][byte kind][body]</c>; bodies are written with <see cref="WireWriter"/>.
    /// </summary>
    public enum HostMessageKind : byte
    {
        // IDE → host
        UpdateXaml = 1,
        RenderInfo = 2,
        Pointer = 3,
        Key = 4,
        HitTest = 5,
        Shutdown = 6,
        FrameRate = 7,
        FindElements = 8,
        RenderVariants = 9,

        // host → IDE
        Started = 101,
        XamlResult = 102,
        Frame = 103,
        HitResult = 104,
        ElementsResult = 105,
        VariantResult = 106,
    }

    public enum WirePointerKind : byte { Move = 0, Press = 1, Release = 2, Wheel = 3, Leave = 4 }

    public enum WireKeyKind : byte { Down = 0, Up = 1, Text = 2 }

    /// <summary>The theme variant of a <see cref="HostMessageKind.RenderVariants"/> item.</summary>
    public enum WireTheme : byte { Document = 0, Light = 1, Dark = 2 }

    /// <summary>What the layout checks of a rendered variant can find.</summary>
    public enum LayoutIssueKind : byte
    {
        /// <summary>Text needs more room than its TextBlock has.</summary>
        TextCut = 0,

        /// <summary>An element reaches over the edge of the view or of a clipping container.</summary>
        Outside = 1,

        /// <summary>Two texts are drawn over each other.</summary>
        Overlap = 2,

        /// <summary>Text has too little contrast to what is behind it.</summary>
        Contrast = 3,

        /// <summary>Something to tap is very small (touch form factors only).</summary>
        SmallTarget = 4,
    }

    public static class HostWireConstants
    {
        /// <summary>Bumped when the protocol changes incompatibly; the host refuses other versions.</summary>
        public const int ProtocolVersion = 2;

        /// <summary>Largest accepted message body (a 4096×4096 BGRA frame plus headers).</summary>
        public const int MaxBody = 4096 * 4096 * 4 + 1024;
    }

    /// <summary>Writes one message body. Strings are UTF-8 with a length prefix; null is encoded as length -1.</summary>
    public sealed class WireWriter
    {
        private readonly MemoryStream _buffer = new MemoryStream();
        private readonly BinaryWriter _writer;

        public WireWriter(HostMessageKind kind)
        {
            Kind = kind;
            _writer = new BinaryWriter(_buffer, new UTF8Encoding(false), leaveOpen: true);
        }

        public HostMessageKind Kind { get; }

        public WireWriter Bool(bool v) { _writer.Write(v); return this; }
        public WireWriter Byte(byte v) { _writer.Write(v); return this; }
        public WireWriter Int(int v) { _writer.Write(v); return this; }
        public WireWriter Long(long v) { _writer.Write(v); return this; }
        public WireWriter Double(double v) { _writer.Write(v); return this; }

        public WireWriter String(string? v)
        {
            if (v == null) { _writer.Write(-1); return this; }
            var bytes = Encoding.UTF8.GetBytes(v);
            _writer.Write(bytes.Length);
            _writer.Write(bytes);
            return this;
        }

        public WireWriter Bytes(byte[] data, int offset, int count)
        {
            _writer.Write(count);
            _writer.Write(data, offset, count);
            return this;
        }

        internal ArraySegment<byte> Body()
        {
            _writer.Flush();
            return new ArraySegment<byte>(_buffer.GetBuffer(), 0, (int)_buffer.Length);
        }
    }

    public sealed class WireReader
    {
        private readonly BinaryReader _reader;

        public WireReader(HostMessageKind kind, byte[] body)
        {
            Kind = kind;
            _reader = new BinaryReader(new MemoryStream(body, writable: false), new UTF8Encoding(false));
        }

        public HostMessageKind Kind { get; }

        public bool Bool() => _reader.ReadBoolean();
        public byte Byte() => _reader.ReadByte();
        public int Int() => _reader.ReadInt32();
        public long Long() => _reader.ReadInt64();
        public double Double() => _reader.ReadDouble();

        public string? String()
        {
            var length = _reader.ReadInt32();
            if (length < 0) return null;
            return Encoding.UTF8.GetString(_reader.ReadBytes(length));
        }

        public byte[] Bytes() => _reader.ReadBytes(_reader.ReadInt32());

        /// <summary>Whether the message has more fields: ones added at the end are absent in messages of older hosts.</summary>
        public bool HasMore => _reader.BaseStream.Position < _reader.BaseStream.Length;
    }

    /// <summary>Framing over a duplex stream (a named pipe). Writes are serialized; reads must come from one thread.</summary>
    public sealed class WireChannel : IDisposable
    {
        private readonly Stream _stream;
        private readonly SemaphoreSlim _writeLock = new SemaphoreSlim(1, 1);
        private readonly byte[] _header = new byte[5];

        public WireChannel(Stream stream) => _stream = stream;

        public async Task SendAsync(WireWriter message, CancellationToken ct = default)
        {
            var body = message.Body();
            var header = new byte[5];
            WriteInt(header, body.Count);
            header[4] = (byte)message.Kind;
            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await _stream.WriteAsync(header, 0, header.Length, ct).ConfigureAwait(false);
                if (body.Count > 0) await _stream.WriteAsync(body.Array!, body.Offset, body.Count, ct).ConfigureAwait(false);
                await _stream.FlushAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        /// <summary>Synchronous send, for the host's UI thread.</summary>
        public void Send(WireWriter message)
        {
            var body = message.Body();
            var header = new byte[5];
            WriteInt(header, body.Count);
            header[4] = (byte)message.Kind;
            _writeLock.Wait();
            try
            {
                _stream.Write(header, 0, header.Length);
                if (body.Count > 0) _stream.Write(body.Array!, body.Offset, body.Count);
                _stream.Flush();
            }
            finally
            {
                _writeLock.Release();
            }
        }

        /// <summary>Reads the next message; null at the end of the stream.</summary>
        public async Task<WireReader?> ReadAsync(CancellationToken ct = default)
        {
            if (!await ReadExactlyAsync(_header, 5, ct).ConfigureAwait(false)) return null;
            var length = BitConverter.ToInt32(_header, 0);
            if (length < 0 || length > HostWireConstants.MaxBody) throw new InvalidDataException($"Bad message length {length}.");
            var kind = (HostMessageKind)_header[4];
            var body = new byte[length];
            if (length > 0 && !await ReadExactlyAsync(body, length, ct).ConfigureAwait(false)) return null;
            return new WireReader(kind, body);
        }

        private async Task<bool> ReadExactlyAsync(byte[] buffer, int count, CancellationToken ct)
        {
            var read = 0;
            while (read < count)
            {
                var n = await _stream.ReadAsync(buffer, read, count - read, ct).ConfigureAwait(false);
                if (n == 0) return false;
                read += n;
            }
            return true;
        }

        private static void WriteInt(byte[] buffer, int value)
        {
            buffer[0] = (byte)value;
            buffer[1] = (byte)(value >> 8);
            buffer[2] = (byte)(value >> 16);
            buffer[3] = (byte)(value >> 24);
        }

        public void Dispose()
        {
            try { _stream.Dispose(); } catch { /* ignore */ }
        }
    }
}
