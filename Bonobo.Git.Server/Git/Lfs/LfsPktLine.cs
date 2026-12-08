using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace Bonobo.Git.Server.Git.Lfs
{
    public enum LfsPktType
    {
        /// <summary>The stream ended where a packet was expected.</summary>
        End,
        /// <summary>0000: ends a message.</summary>
        Flush,
        /// <summary>0001: separates the arguments of a message from its data.</summary>
        Delim,
        Data
    }

    /// <summary>
    /// Reads git's pkt-line framing: four hex digits giving the length of the packet INCLUDING those four digits,
    /// then the payload. 0000 and 0001 are the flush and delimiter packets and carry no payload.
    /// </summary>
    public class LfsPktLineReader
    {
        private readonly Stream _stream;
        private readonly byte[] _header = new byte[4];

        public LfsPktLineReader(Stream stream)
        {
            _stream = stream;
        }

        /// <summary>The payload of the packet just read, when it was a Data packet.</summary>
        public byte[] Payload { get; private set; }

        public LfsPktType Read()
        {
            Payload = null;

            int got = ReadFully(_header, 4);
            if (got == 0)
            {
                return LfsPktType.End;
            }
            if (got < 4)
            {
                throw new EndOfStreamException("The stream ended inside a pkt-line header.");
            }

            int length;
            if (!Int32.TryParse(Encoding.ASCII.GetString(_header), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out length))
            {
                throw new InvalidDataException("Malformed pkt-line header.");
            }

            if (length == 0)
            {
                return LfsPktType.Flush;
            }
            if (length == 1)
            {
                return LfsPktType.Delim;
            }
            if (length < 4)
            {
                throw new InvalidDataException("Unsupported pkt-line header.");
            }

            var payload = new byte[length - 4];
            if (ReadFully(payload, payload.Length) < payload.Length)
            {
                throw new EndOfStreamException("The stream ended inside a pkt-line.");
            }
            Payload = payload;
            return LfsPktType.Data;
        }

        /// <summary>The payload as text, without the line feed that ends a text packet.</summary>
        public string PayloadText
        {
            get
            {
                string text = Encoding.UTF8.GetString(Payload);
                return text.EndsWith("\n", StringComparison.Ordinal) ? text.Substring(0, text.Length - 1) : text;
            }
        }

        private int ReadFully(byte[] buffer, int count)
        {
            int total = 0;
            while (total < count)
            {
                int read = _stream.Read(buffer, total, count - total);
                if (read <= 0)
                {
                    break;
                }
                total += read;
            }
            return total;
        }
    }

    public class LfsPktLineWriter
    {
        /// <summary>Well under git's limit of 65516 payload bytes per packet.</summary>
        public const int MaxDataPayload = 32768;

        private static readonly byte[] FlushPacket = Encoding.ASCII.GetBytes("0000");
        private static readonly byte[] DelimPacket = Encoding.ASCII.GetBytes("0001");

        private readonly Stream _stream;

        public LfsPktLineWriter(Stream stream)
        {
            _stream = stream;
        }

        /// <summary>Writes one text packet; the line feed is added here.</summary>
        public void WriteLine(string text)
        {
            byte[] payload = Encoding.UTF8.GetBytes(text + "\n");
            WriteData(payload, 0, payload.Length);
        }

        public void WriteData(byte[] buffer, int offset, int count)
        {
            while (count > 0)
            {
                int chunk = Math.Min(count, MaxDataPayload);
                byte[] header = Encoding.ASCII.GetBytes((chunk + 4).ToString("x4", CultureInfo.InvariantCulture));
                _stream.Write(header, 0, 4);
                _stream.Write(buffer, offset, chunk);
                offset += chunk;
                count -= chunk;
            }
        }

        public void WriteDelim()
        {
            _stream.Write(DelimPacket, 0, 4);
        }

        /// <summary>Ends the message and pushes it to the client.</summary>
        public void WriteFlush()
        {
            _stream.Write(FlushPacket, 0, 4);
            _stream.Flush();
        }
    }

    /// <summary>
    /// The binary body of a put-object: the payloads of the data packets up to the flush packet, as one stream.
    /// A stream that ends before the flush packet throws, so a cut connection is never mistaken for the end of the object.
    /// </summary>
    public class LfsPktLineDataStream : Stream
    {
        private readonly LfsPktLineReader _reader;
        private byte[] _current;
        private int _position;
        private bool _finished;

        public LfsPktLineDataStream(LfsPktLineReader reader)
        {
            _reader = reader;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            while (!_finished && (_current == null || _position == _current.Length))
            {
                switch (_reader.Read())
                {
                    case LfsPktType.Data:
                        _current = _reader.Payload;
                        _position = 0;
                        break;
                    case LfsPktType.Flush:
                        _finished = true;
                        break;
                    case LfsPktType.End:
                        throw new EndOfStreamException("The stream ended inside an object.");
                    default:
                        throw new InvalidDataException("Unexpected delimiter inside an object.");
                }
            }

            if (_finished)
            {
                return 0;
            }

            int copied = Math.Min(count, _current.Length - _position);
            Buffer.BlockCopy(_current, _position, buffer, offset, copied);
            _position += copied;
            return copied;
        }

        /// <summary>Skips whatever is left of the body, so that the next command can be read.</summary>
        public void Drain()
        {
            var buffer = new byte[8192];
            while (Read(buffer, 0, buffer.Length) > 0)
            {
            }
        }

        public override bool CanRead { get { return true; } }
        public override bool CanSeek { get { return false; } }
        public override bool CanWrite { get { return false; } }
        public override long Length { get { throw new NotSupportedException(); } }
        public override long Position
        {
            get { throw new NotSupportedException(); }
            set { throw new NotSupportedException(); }
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
        public override void SetLength(long value) { throw new NotSupportedException(); }
        public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }
    }
}
