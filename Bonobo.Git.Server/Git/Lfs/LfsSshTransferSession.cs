using Serilog;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace Bonobo.Git.Server.Git.Lfs
{
    /// <summary>
    /// The server side of git-lfs's "pure SSH" protocol (git-lfs-transfer, git-lfs 3.0 and later), for ONE repository:
    /// https://github.com/git-lfs/git-lfs/blob/main/docs/proposals/ssh_adapter.md
    ///
    /// The client runs 'git-lfs-transfer {repository} {upload|download}' over SSH and then talks pkt-line on the
    /// connection: batch, put-object, verify-object, get-object, quit. The objects never go through HTTP.
    /// No SSH and no process in here, only two streams, so it is unit-testable.
    /// The file locking commands are not implemented, and the 'locking' capability is therefore not advertised.
    /// </summary>
    public class LfsSshTransferSession
    {
        private readonly LfsObjectStore _store;
        private readonly bool _allowDownload;
        private readonly bool _allowUpload;
        private LfsPktLineReader _reader;
        private LfsPktLineWriter _writer;

        /// <param name="allowDownload">The user has Pull access</param>
        /// <param name="allowUpload">The session was opened for 'upload' and the user has Push access</param>
        public LfsSshTransferSession(LfsObjectStore store, bool allowDownload, bool allowUpload)
        {
            _store = store;
            _allowDownload = allowDownload;
            _allowUpload = allowUpload;
        }

        /// <summary>Serves the client until it sends 'quit' or hangs up.</summary>
        public void Run(Stream input, Stream output)
        {
            _reader = new LfsPktLineReader(input);
            _writer = new LfsPktLineWriter(output);

            // The server speaks first
            _writer.WriteLine("version=1");
            _writer.WriteFlush();

            while (true)
            {
                LfsPktType type = _reader.Read();
                if (type == LfsPktType.End)
                {
                    return;
                }
                if (type != LfsPktType.Data)
                {
                    WriteError(400, "A command was expected");
                    continue;
                }

                string line = _reader.PayloadText;
                int space = line.IndexOf(' ');
                string command = space < 0 ? line : line.Substring(0, space);
                string operand = space < 0 ? String.Empty : line.Substring(space + 1);

                switch (command)
                {
                    case "version":
                        SkipToFlush();
                        if (operand == "1")
                        {
                            WriteStatus(200);
                        }
                        else
                        {
                            WriteError(400, "Only version 1 of the protocol is supported");
                        }
                        break;
                    case "batch":
                        Batch();
                        break;
                    case "put-object":
                        PutObject(operand);
                        break;
                    case "verify-object":
                        VerifyObject(operand);
                        break;
                    case "get-object":
                        GetObject(operand);
                        break;
                    case "quit":
                        SkipToFlush();
                        WriteStatus(200);
                        return;
                    default:
                        SkipToFlush();
                        WriteError(400, "Unknown command '" + command + "'");
                        break;
                }
            }
        }

        private void Batch()
        {
            bool hasBody;
            Dictionary<string, string> arguments = ReadArguments(out hasBody);

            var specs = new List<LfsObjectSpec>();
            bool malformed = false;
            if (hasBody)
            {
                LfsPktType type;
                while ((type = _reader.Read()) == LfsPktType.Data)
                {
                    // {oid} {size} [key=value ...]
                    string[] parts = _reader.PayloadText.Split(' ');
                    long size;
                    if (parts.Length < 2 || !LfsObjectStore.IsValidOid(parts[0]) || !TryParseSize(parts[1], out size))
                    {
                        malformed = true;
                        continue;
                    }
                    specs.Add(new LfsObjectSpec { Oid = parts[0], Size = size });
                }
                RequireFlush(type);
            }

            string hashAlgorithm;
            if (arguments.TryGetValue("hash-algo", out hashAlgorithm) && hashAlgorithm != "sha256")
            {
                WriteError(400, "Only the 'sha256' hash algorithm is supported");
                return;
            }
            if (malformed)
            {
                WriteError(400, "Invalid object id or size");
                return;
            }
            if (specs.Count > LfsBatchHandler.MaxObjectsPerBatch)
            {
                WriteError(400, "Too many objects in one batch (maximum " + LfsBatchHandler.MaxObjectsPerBatch + ")");
                return;
            }
            if (!_allowUpload && !_allowDownload)
            {
                WriteError(403, "You do not have access to this repository");
                return;
            }

            _writer.WriteLine("status 200");
            _writer.WriteDelim();
            foreach (LfsObjectSpec spec in specs)
            {
                long storedSize;
                bool stored = _store.TryGetSize(spec.Oid, out storedSize) && storedSize == spec.Size;

                // An upload session asks what to send, a download session what it can fetch.
                // 'noop' is both "already on the server" and "not on the server": the client knows which it asked.
                string action = _allowUpload
                    ? (stored ? "noop" : "upload")
                    : (stored ? "download" : "noop");

                _writer.WriteLine(spec.Oid + " " + spec.Size.ToString(CultureInfo.InvariantCulture) + " " + action);
            }
            _writer.WriteFlush();
        }

        private void PutObject(string oid)
        {
            bool hasBody;
            Dictionary<string, string> arguments = ReadArguments(out hasBody);
            var body = hasBody ? new LfsPktLineDataStream(_reader) : null;

            // Whatever the answer is, the body has to be read first: the next command comes after it
            string refusal = null;
            int refusalStatus = 400;
            long size = -1;
            string sizeText;
            if (!_allowUpload)
            {
                refusalStatus = 403;
                refusal = "You do not have permission to push to this repository";
            }
            else if (!LfsObjectStore.IsValidOid(oid))
            {
                refusal = "Invalid object id";
            }
            else if (!arguments.TryGetValue("size", out sizeText) || !TryParseSize(sizeText, out size))
            {
                refusal = "The size of the object is required";
            }

            if (refusal != null)
            {
                if (body != null)
                {
                    body.Drain();
                }
                WriteError(refusalStatus, refusal);
                return;
            }

            LfsSaveResult result = _store.Save(oid, (Stream)body ?? Stream.Null, size);
            switch (result)
            {
                case LfsSaveResult.HashMismatch:
                    Log.Warning("LfsSsh: upload of {Oid} refused, the content does not match its id", oid);
                    WriteError(400, "The content does not match the object id (sha256)");
                    break;
                case LfsSaveResult.SizeMismatch:
                    Log.Warning("LfsSsh: upload of {Oid} refused, size mismatch", oid);
                    WriteError(400, "The content size does not match");
                    break;
                default:
                    Log.Information("LfsSsh: {Oid} {Result}", oid, result);
                    WriteStatus(200);
                    break;
            }
        }

        private void VerifyObject(string oid)
        {
            bool hasBody;
            Dictionary<string, string> arguments = ReadArguments(out hasBody);
            if (hasBody)
            {
                SkipToFlush();
            }

            long size;
            long storedSize;
            string sizeText;
            if (!_allowUpload)
            {
                WriteError(403, "You do not have permission to push to this repository");
            }
            else if (!LfsObjectStore.IsValidOid(oid) || !arguments.TryGetValue("size", out sizeText) || !TryParseSize(sizeText, out size))
            {
                WriteError(400, "Malformed verify request");
            }
            else if (!_store.TryGetSize(oid, out storedSize))
            {
                WriteError(404, "Object does not exist");
            }
            else if (storedSize != size)
            {
                WriteError(409, "Object size does not match");
            }
            else
            {
                WriteStatus(200);
            }
        }

        private void GetObject(string oid)
        {
            SkipToFlush();

            if (!_allowDownload)
            {
                WriteError(403, "You do not have permission to pull from this repository");
                return;
            }

            long size;
            if (!LfsObjectStore.IsValidOid(oid) || !_store.TryGetSize(oid, out size))
            {
                WriteError(404, "Object does not exist");
                return;
            }

            using (var file = new FileStream(_store.GetObjectPath(oid), FileMode.Open, FileAccess.Read, FileShare.Read, 81920))
            {
                _writer.WriteLine("status 200");
                _writer.WriteLine("size=" + file.Length.ToString(CultureInfo.InvariantCulture));
                _writer.WriteDelim();

                var buffer = new byte[LfsPktLineWriter.MaxDataPayload];
                int read;
                while ((read = file.Read(buffer, 0, buffer.Length)) > 0)
                {
                    _writer.WriteData(buffer, 0, read);
                }
                _writer.WriteFlush();
            }
        }

        /// <summary>
        /// Reads the 'key=value' lines that follow a command, up to the delimiter (a body follows) or the flush (it does not).
        /// Unknown arguments are kept and simply never looked at, as the protocol asks.
        /// </summary>
        private Dictionary<string, string> ReadArguments(out bool hasBody)
        {
            var arguments = new Dictionary<string, string>(StringComparer.Ordinal);
            LfsPktType type;
            while ((type = _reader.Read()) == LfsPktType.Data)
            {
                string line = _reader.PayloadText;
                int equals = line.IndexOf('=');
                if (equals > 0)
                {
                    arguments[line.Substring(0, equals)] = line.Substring(equals + 1);
                }
            }
            hasBody = type == LfsPktType.Delim;
            if (!hasBody)
            {
                RequireFlush(type);
            }
            return arguments;
        }

        /// <summary>Skips the rest of the current message, body included.</summary>
        private void SkipToFlush()
        {
            LfsPktType type;
            while ((type = _reader.Read()) != LfsPktType.Flush)
            {
                RequireNotEnd(type);
            }
        }

        private static void RequireFlush(LfsPktType type)
        {
            RequireNotEnd(type);
            if (type != LfsPktType.Flush)
            {
                throw new InvalidDataException("A flush packet was expected.");
            }
        }

        private static void RequireNotEnd(LfsPktType type)
        {
            if (type == LfsPktType.End)
            {
                throw new EndOfStreamException("The stream ended inside a message.");
            }
        }

        private static bool TryParseSize(string text, out long size)
        {
            return Int64.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out size);
        }

        private void WriteStatus(int status)
        {
            _writer.WriteLine("status " + status.ToString(CultureInfo.InvariantCulture));
            _writer.WriteFlush();
        }

        private void WriteError(int status, string message)
        {
            _writer.WriteLine("status " + status.ToString(CultureInfo.InvariantCulture));
            _writer.WriteDelim();
            _writer.WriteLine(message);
            _writer.WriteFlush();
        }
    }
}
