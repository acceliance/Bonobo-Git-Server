using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Bonobo.Git.Server.Git.Lfs;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Bonobo.Git.Server.Test.Unit
{
    [TestClass]
    public class LfsSshTransferSessionTest
    {
        private const string Flush = "<flush>";
        private const string Delim = "<delim>";

        private string _repository;
        private LfsObjectStore _store;
        private MemoryStream _request;
        private LfsPktLineWriter _client;

        [TestInitialize]
        public void Init()
        {
            _repository = Path.Combine(Path.GetTempPath(), "lfs-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_repository);
            _store = new LfsObjectStore(_repository);
            _request = new MemoryStream();
            _client = new LfsPktLineWriter(_request);
        }

        [TestCleanup]
        public void Cleanup()
        {
            Directory.Delete(_repository, true);
        }

        private string Store(byte[] content)
        {
            string oid = LfsObjectStoreTest.OidOf(content);
            _store.Save(oid, new MemoryStream(content), content.Length);
            return oid;
        }

        private void Send(params string[] packets)
        {
            foreach (string packet in packets)
            {
                if (packet == Flush) _client.WriteFlush();
                else if (packet == Delim) _client.WriteDelim();
                else _client.WriteLine(packet);
            }
        }

        /// <summary>Runs the session on what was sent, and returns the raw answer WITHOUT the capability advertisement.</summary>
        private LfsPktLineReader Run(bool upload, bool allowDownload = true)
        {
            var output = new MemoryStream();
            new LfsSshTransferSession(_store, allowDownload, upload).Run(new MemoryStream(_request.ToArray()), output);

            var reader = new LfsPktLineReader(new MemoryStream(output.ToArray()));
            Assert.AreEqual(LfsPktType.Data, reader.Read());
            Assert.AreEqual("version=1", reader.PayloadText);
            Assert.AreEqual(LfsPktType.Flush, reader.Read());
            return reader;
        }

        /// <summary>The next message of the answer, as text packets.</summary>
        private static List<string> Message(LfsPktLineReader reader)
        {
            var packets = new List<string>();
            while (true)
            {
                switch (reader.Read())
                {
                    case LfsPktType.Flush:
                        return packets;
                    case LfsPktType.Delim:
                        packets.Add(Delim);
                        break;
                    case LfsPktType.Data:
                        packets.Add(reader.PayloadText);
                        break;
                    default:
                        Assert.Fail("The answer ended inside a message");
                        break;
                }
            }
        }

        private static void AssertMessage(LfsPktLineReader reader, params string[] expected)
        {
            CollectionAssert.AreEqual(expected, Message(reader));
        }

        private static void AssertEnd(LfsPktLineReader reader)
        {
            Assert.AreEqual(LfsPktType.End, reader.Read());
        }

        [TestMethod]
        public void AdvertisesVersionOnlyAndAcceptsIt()
        {
            Send("version 1", Flush, "quit", Flush);

            var answer = Run(upload: false);

            AssertMessage(answer, "status 200");
            AssertMessage(answer, "status 200");
            AssertEnd(answer);
        }

        [TestMethod]
        public void OtherVersionsAreRefused()
        {
            Send("version 2", Flush);

            Assert.AreEqual("status 400", Message(Run(upload: false))[0]);
        }

        [TestMethod]
        public void ClientHangingUpEndsTheSession()
        {
            AssertEnd(Run(upload: false));
        }

        [TestMethod]
        public void UploadBatch_AsksOnlyForMissingObjects()
        {
            string stored = Store(new byte[] { 1, 2, 3 });
            string missing = new string('a', 64);
            Send("batch", "transfer=basic", "hash-algo=sha256", "refname=refs/heads/main", Delim,
                stored + " 3", missing + " 10", Flush);

            AssertMessage(Run(upload: true), "status 200", Delim, stored + " 3 noop", missing + " 10 upload");
        }

        [TestMethod]
        public void UploadBatch_ObjectStoredWithAnotherSizeIsUploadedAgain()
        {
            string stored = Store(new byte[] { 1, 2, 3 });
            Send("batch", Delim, stored + " 4", Flush);

            AssertMessage(Run(upload: true), "status 200", Delim, stored + " 4 upload");
        }

        [TestMethod]
        public void DownloadBatch_OffersOnlyStoredObjects()
        {
            string stored = Store(new byte[] { 1, 2, 3 });
            string missing = new string('a', 64);
            Send("batch", Delim, stored + " 3", missing + " 10", Flush);

            AssertMessage(Run(upload: false), "status 200", Delim, stored + " 3 download", missing + " 10 noop");
        }

        [TestMethod]
        public void Batch_MalformedObjectLineIsRefusedAndTheSessionGoesOn()
        {
            Send("batch", Delim, "../../etc/passwd 3", Flush, "quit", Flush);

            var answer = Run(upload: false);

            Assert.AreEqual("status 400", Message(answer)[0]);
            AssertMessage(answer, "status 200");
        }

        [TestMethod]
        public void Batch_UnknownHashAlgorithmIsRefused()
        {
            Send("batch", "hash-algo=sha512", Delim, new string('a', 64) + " 3", Flush);

            Assert.AreEqual("status 400", Message(Run(upload: true))[0]);
        }

        [TestMethod]
        public void PutObject_StoresTheObject_AcrossSeveralPackets()
        {
            var content = new byte[150000];
            new Random(1).NextBytes(content);
            string oid = LfsObjectStoreTest.OidOf(content);

            Send("put-object " + oid, "size=" + content.Length, Delim);
            _client.WriteData(content, 0, 100000);
            _client.WriteData(content, 100000, 50000);
            Send(Flush, "verify-object " + oid, "size=" + content.Length, Flush);

            var answer = Run(upload: true);

            AssertMessage(answer, "status 200");
            AssertMessage(answer, "status 200");
            CollectionAssert.AreEqual(content, File.ReadAllBytes(_store.GetObjectPath(oid)));
        }

        [TestMethod]
        public void PutObject_ContentNotMatchingItsIdIsRefused()
        {
            string oid = new string('a', 64);
            Send("put-object " + oid, "size=3", Delim);
            _client.WriteData(new byte[] { 1, 2, 3 }, 0, 3);
            Send(Flush, "quit", Flush);

            var answer = Run(upload: true);

            Assert.AreEqual("status 400", Message(answer)[0]);
            AssertMessage(answer, "status 200");   // the body was consumed: the next command is understood
            long size;
            Assert.IsFalse(_store.TryGetSize(oid, out size));
        }

        [TestMethod]
        public void PutObject_WrongSizeIsRefused()
        {
            var content = new byte[] { 1, 2, 3 };
            string oid = LfsObjectStoreTest.OidOf(content);
            Send("put-object " + oid, "size=4", Delim);
            _client.WriteData(content, 0, 3);
            Send(Flush);

            Assert.AreEqual("status 400", Message(Run(upload: true))[0]);
            long size;
            Assert.IsFalse(_store.TryGetSize(oid, out size));
        }

        [TestMethod]
        public void PutObject_IsForbiddenInADownloadSession()
        {
            var content = new byte[] { 1, 2, 3 };
            string oid = LfsObjectStoreTest.OidOf(content);
            Send("put-object " + oid, "size=3", Delim);
            _client.WriteData(content, 0, 3);
            Send(Flush, "quit", Flush);

            var answer = Run(upload: false);

            Assert.AreEqual("status 403", Message(answer)[0]);
            AssertMessage(answer, "status 200");
            long size;
            Assert.IsFalse(_store.TryGetSize(oid, out size));
        }

        [TestMethod]
        public void PutObject_CutConnectionStoresNothing()
        {
            var content = new byte[] { 1, 2, 3 };
            string oid = LfsObjectStoreTest.OidOf(content);
            Send("put-object " + oid, "size=3", Delim);
            _client.WriteData(content, 0, 3);   // no flush: the client died

            Assert.ThrowsExactly<EndOfStreamException>(() => Run(upload: true));
            long size;
            Assert.IsFalse(_store.TryGetSize(oid, out size));
        }

        [TestMethod]
        public void VerifyObject_ReportsMissingAndMismatchingObjects()
        {
            string stored = Store(new byte[] { 1, 2, 3 });
            Send("verify-object " + new string('a', 64), "size=3", Flush,
                "verify-object " + stored, "size=4", Flush,
                "verify-object " + stored, "size=3", Flush);

            var answer = Run(upload: true);

            Assert.AreEqual("status 404", Message(answer)[0]);
            Assert.AreEqual("status 409", Message(answer)[0]);
            AssertMessage(answer, "status 200");
        }

        [TestMethod]
        public void GetObject_SendsSizeThenContent()
        {
            var content = new byte[100000];
            new Random(2).NextBytes(content);
            string oid = Store(content);
            Send("get-object " + oid, Flush);

            var answer = Run(upload: false);

            Assert.AreEqual(LfsPktType.Data, answer.Read());
            Assert.AreEqual("status 200", answer.PayloadText);
            Assert.AreEqual(LfsPktType.Data, answer.Read());
            Assert.AreEqual("size=100000", answer.PayloadText);
            Assert.AreEqual(LfsPktType.Delim, answer.Read());
            var received = new MemoryStream();
            new LfsPktLineDataStream(answer).CopyTo(received);
            CollectionAssert.AreEqual(content, received.ToArray());
            AssertEnd(answer);
        }

        [TestMethod]
        public void GetObject_MissingOrInvalidObjectIsNotFound()
        {
            Send("get-object " + new string('a', 64), Flush, "get-object ..\\..\\secret", Flush);

            var answer = Run(upload: false);

            Assert.AreEqual("status 404", Message(answer)[0]);
            Assert.AreEqual("status 404", Message(answer)[0]);
        }

        [TestMethod]
        public void GetObject_NeedsPullAccess()
        {
            string oid = Store(new byte[] { 1, 2, 3 });
            Send("get-object " + oid, Flush);

            Assert.AreEqual("status 403", Message(Run(upload: true, allowDownload: false))[0]);
        }

        [TestMethod]
        public void UnknownCommand_LockingIncluded_IsRefusedAndTheSessionGoesOn()
        {
            Send("lock", "path=big.tar", Flush, "quit", Flush);

            var answer = Run(upload: true);

            Assert.AreEqual("status 400", Message(answer)[0]);
            AssertMessage(answer, "status 200");
        }

        [TestMethod]
        public void GarbageInsteadOfPktLineIsAnError()
        {
            byte[] garbage = Encoding.ASCII.GetBytes("hello world");
            _request.Write(garbage, 0, garbage.Length);

            Assert.ThrowsExactly<InvalidDataException>(() => Run(upload: false));
        }
    }
}
