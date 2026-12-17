using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using InazumaSearch.Core;
using InazumaSearch.Core.Crawl;
using InazumaSearch.Core.Crawl.Work;
using InazumaSearch.Groonga;
using InazumaSearch.Groonga.Exceptions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace InazumaSearchUnitTest
{
    [TestClass]
    public class GroongaReliabilityTest
    {
        private const string One = "[[0,1,0],1]";
        private const string Empty = "[[0,1,0],[[[0],[]]]]";
        private const string Corrupt = "[[-53,1,0,\"secret\",[]]]";
        private readonly string directory = Path.Combine(Path.GetTempPath(), "GroongaTest-" + Guid.NewGuid());

        [TestCleanup]
        public void Cleanup()
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }

        private sealed class Fake : Manager
        {
            internal readonly List<string> Sent = new List<string>();
            internal Func<string> Reply;
            internal bool BrokenWrite, Dead, Stuck;
            internal int Starts, TimeoutMs = 3000;
            internal Fake(string path, string response = One) : base(path, path, false)
            {
                Reply = () => response;
                Boot();
            }
            internal override void StartProcess() { Starts++; }
            internal override bool FinishProcess() { return !Stuck; }
            internal override bool Exited { get { return Dead; } }
            internal override int TimeoutFor(string name) { return TimeoutMs; }
            internal override void WriteLine(string line)
            {
                if (BrokenWrite) throw new IOException("secret");
                Sent.Add(line);
            }
            internal override string ReadLine()
            {
                if (Sent.Last() == "status") return "[[0,1,0],{\"version\":\"11.0.0\"}]";
                if (Sent.Last() == "quit") return "[[0,1,0],true]";
                return Reply();
            }
        }

        private class TestApp : Application
        {
            internal TestApp(Manager manager)
            {
                GM = manager;
                Logger = manager.Logger;
                UserSettings = new UserSetting.Store(null);
                Crawler = new Crawler(this);
            }
        }

        private static int Load(Manager manager)
        {
            return manager.Load(new[] { new Dictionary<string, object> { { "_key", "existing" }, { "body", "secret" } } }, Table.Documents);
        }

        // ファイル解析とサムネイルだけを省略し、実際の成功加算と200件境界を通す。
        private class Update : DocumentFileUpdate
        {
            internal Update(Application app) : base(app, false, "secret", null) { }
            protected override UpdateResult UpdateMain(Result result, IProgress<ProgressState> progress)
            {
                StoreDocument(_app.GM, new Dictionary<string, object> { { "_key", "existing" }, { "body", "secret" } });
                return UpdateResult.SUCCESS;
            }
        }

        private static GroongaFailure Fails(Action action, FailureKind kind)
        {
            try { action(); }
            catch (GroongaFailure ex)
            {
                Assert.AreEqual(kind, ex.Kind);
                Assert.IsFalse(ex.ToString().Contains("secret"));
                Assert.IsNull(ex.InnerException);
                return ex;
            }
            Assert.Fail("Expected " + kind);
            return null;
        }

        [DataTestMethod]
        [DataRow(null, FailureKind.EndOfStream)]
        [DataRow(" ", FailureKind.EmptyLine)]
        [DataRow("{secret", FailureKind.InvalidJson)]
        [DataRow("[[0,1],true]", FailureKind.InvalidHeader)]
        [DataRow("[[-53,1,2]]", FailureKind.InvalidHeader)]
        [DataRow("[[0,1,2]]", FailureKind.InvalidBody)]
        [DataRow("[[0,1,2],[]]", FailureKind.InvalidBody)]
        public void InvalidResponseIsNotZeroHits(string response, FailureKind kind)
        {
            var manager = new Fake(directory, response);
            Fails(() => manager.Select(Table.Documents, limit: 0), kind);
            Fails(() => manager.Select(Table.Documents), FailureKind.PendingReview);
            Assert.AreEqual(2, manager.Sent.Count);
        }

        [DataTestMethod]
        [DataRow(null, FailureKind.EndOfStream)]
        [DataRow("[[0,1,0],0]", FailureKind.UnexpectedCount)]
        [DataRow("[[0,1,0],2]", FailureKind.UnexpectedCount)]
        [DataRow("[[-35,1,0,\"secret\"]]", FailureKind.Command)]
        [DataRow(Corrupt, FailureKind.Corrupt)]
        [DataRow("write", FailureKind.Send)]
        public void UnconfirmedUpdateSurvivesRestart(string response, FailureKind kind)
        {
            var manager = new Fake(directory, response) { BrokenWrite = response == "write" };
            var app = new TestApp(manager);
            var result = new Result();
            var ex = Fails(() => new Update(app).Execute(null, result, CancellationToken.None), kind);
            StringAssert.Contains(ex.Diagnostic, "command=load");
            StringAssert.Contains(ex.Diagnostic, "version=11.0.0");
            Assert.AreEqual(0, result.Updated);
            Assert.IsFalse(manager.Sent.Any(s => s.StartsWith("delete")));
            Assert.IsTrue(manager.Sent.Count(s => s.StartsWith("load")) <= 1);
            Assert.IsFalse(app.Crawler.CanStartCrawl);
            app.Crawler.StartAlwaysCrawl();
            Assert.IsFalse(app.Crawler.AlwaysCrawlIsRunning);
            manager.CloseOnExit();
            Fails(() => new Fake(directory), FailureKind.PendingReview);
        }

        [DataTestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public void WaitingWriterCannotPassFailedLoadOrPurge(bool purge)
        {
            var manager = new Fake(directory);
            var inside = new ManualResetEventSlim();
            var release = new ManualResetEventSlim();
            manager.Reply = () => { inside.Set(); release.Wait(2000); return Corrupt; };
            var first = Task.Run(() => Fails(() =>
            {
                if (purge) manager.Delete(Table.Documents, key: "existing");
                else Load(manager);
            }, FailureKind.Corrupt));
            Assert.IsTrue(inside.Wait(2000));
            var waiting = new ManualResetEventSlim();
            var second = Task.Run(() => { waiting.Set(); Fails(() => Load(manager), FailureKind.PendingReview); });
            Assert.IsTrue(waiting.Wait(2000));
            release.Set();
            Assert.IsTrue(Task.WaitAll(new[] { first, second }, 5000));
            Assert.IsTrue(((GroongaCommandError)first.Result).HasLocation);
            Assert.AreEqual(purge ? 0 : 1, manager.Sent.Count(s => s.StartsWith("load")));
        }

        [TestMethod]
        public void OnlySuccessfulBoundaryReboots()
        {
            var manager = new Fake(directory);
            var update = new Update(new TestApp(manager));
            var result = new Result { Updated = 198 };
            update.Execute(null, result, CancellationToken.None);
            Assert.AreEqual(1, manager.Starts);
            update.Execute(null, result, CancellationToken.None);
            Assert.AreEqual(2, manager.Starts);
            Assert.AreEqual(200, result.Updated);
            manager.Shutdown();
            new Fake(directory).Shutdown();
        }

        [TestMethod]
        public void ShutdownSerializesWithSelect()
        {
            var manager = new Fake(directory);
            var inside = new ManualResetEventSlim();
            var release = new ManualResetEventSlim();
            manager.Reply = () => { inside.Set(); release.Wait(2000); return Empty; };
            var read = Task.Run(() => manager.Select(Table.Documents));
            Assert.IsTrue(inside.Wait(2000));
            var stop = Task.Run(() => manager.Shutdown());
            release.Set();
            Assert.IsTrue(Task.WaitAll(new Task[] { read, stop }, 5000));
            Assert.AreEqual(0L, read.Result.SearchResult.NHits);
            Assert.AreEqual("quit", manager.Sent.Last());
            Fails(() => Load(manager), FailureKind.Stopped);
        }

        [TestMethod]
        public void TimeoutCannotSupplyNextResponse()
        {
            var manager = new Fake(directory) { TimeoutMs = 50 };
            manager.Reply = () => { Thread.Sleep(250); return Empty; };
            Fails(() => manager.Select(Table.Documents), FailureKind.Timeout);
            Fails(() => manager.Reboot(), FailureKind.PendingReview);
            Assert.AreEqual(1, manager.Starts);
        }

        [TestMethod]
        public void ReadFailureIsSanitized()
        {
            var manager = new Fake(directory);
            manager.Reply = () => { throw new IOException("secret"); };
            Fails(() => manager.Select(Table.Documents), FailureKind.Receive);
        }

        [DataTestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public void AbnormalExitPreventsRestart(bool alreadyExited)
        {
            var manager = new Fake(directory) { Dead = alreadyExited, Stuck = !alreadyExited };
            Fails(() => manager.Reboot(), FailureKind.Exit);
            Assert.AreEqual(!alreadyExited, manager.Sent.Contains("quit"));
            Assert.AreEqual(1, manager.Starts);
            Fails(() => new Fake(directory), FailureKind.PendingReview);
        }
    }
}
