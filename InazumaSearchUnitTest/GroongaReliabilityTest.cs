using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using InazumaSearch.Core;
using InazumaSearch.Forms;
using Newtonsoft.Json.Linq;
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

        private readonly List<Fake> managers = new List<Fake>();

        private Fake CreateFake(string path, string response = One)
        {
            var manager = new Fake(path, response);
            managers.Add(manager);
            return manager;
        }

        [TestCleanup]
        public void Cleanup()
        {
            foreach (var manager in managers) manager.CloseOnExit();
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

        private sealed class DeniedManager : Manager
        {
            internal int Code;
            public override string GroongaExePath { get { return "groonga.exe"; } }
            internal DeniedManager(string path) : base(path, path, false) { }
            internal override void StartChild() { throw new System.ComponentModel.Win32Exception(Code); }
        }

        [DataTestMethod]
        [DataRow(1260, FailureKind.PolicyBlocked)]
        [DataRow(4551, FailureKind.PolicyBlocked)]
        [DataRow(2, FailureKind.MissingExecutable)]
        [DataRow(5, FailureKind.AccessDenied)]
        [DataRow(999, FailureKind.Start)]
        public void RejectedLaunchPreservesDatabase(int code, FailureKind kind)
        {
            Directory.CreateDirectory(directory);
            var manager = new DeniedManager(directory) { Code = code };
            File.WriteAllText(manager.DBPath, "original");
            Fails(manager.Boot, kind);
            manager.CloseOnExit();
            Assert.IsFalse(manager.Booting);
            Assert.AreEqual("original", File.ReadAllText(manager.DBPath));
            Assert.IsFalse(File.Exists(Path.Combine(directory, ".inazuma-lock")));
            if (kind != FailureKind.Start) CreateFake(directory).CloseOnExit();
        }

        [DataTestMethod]
        [DataRow(1)]
        [DataRow(DocumentRecordReader.PageSize)]
        public void DuplicateDocumentStopsUpdates(int firstPage)
        {
            var manager = CreateFake(directory);
            int next = 0;
            Fails(() => DocumentRecordReader.Read((filter, limit) =>
            {
                var rows = new List<RecordSet.Record>();
                while (rows.Count < limit && next <= firstPage)
                {
                    var key = next == firstPage ? 0 : next;
                    rows.Add(new RecordSet.Record(new[] { "_id", "_key" },
                        new[] { new RecordSet.Column(), new RecordSet.Column() },
                        new JToken[] { ++next, "secret" + key }));
                }
                return rows;
            }, null, CancellationToken.None, () => { }, manager), FailureKind.InvalidDocuments);
            Assert.IsTrue(manager.RecoveryRequired);
            Fails(() => manager.Load(table: Table.Documents, values: new[] { new Dictionary<string, object>() }), FailureKind.PendingReview);
            Assert.AreEqual(1, manager.Sent.Count);
        }

        [DataTestMethod]
        [DataRow("[[0,1,0],[[[2],[[\"_id\",\"UInt32\"],[\"_key\",\"ShortText\"]],[1,\"same\"],[2,\"same\"]]]]")]
        [DataRow("[[0,1,0],[[[1],[[\"_id\",\"UInt32\"]],[1]]]]")]
        [DataRow("[[0,1,0],[[[1],[[\"_id\",\"UInt32\"],[\"_key\",\"ShortText\"]],[null,\"key\"]]]]")]
        [DataRow("[[0,1,0],[[[1],[]]]]")]
        [DataRow(@"[[0,1,0],[[[1],[[""_id"",""UInt32""],[""_key"",""ShortText""]],[1,""f:missing""]]]]")]
        [DataRow(@"[[0,1,0],[[[2],[[""_id"",""UInt32""],[""_key"",""ShortText""],[""file_updated_at"",""Time""],[""size"",""UInt32""],[""file_path"",""ShortText""]],[1,""f:ok"",0,1,""OK""],[2,""f:keep"",0,1,""other""]]]]")]
        public void IncompleteManualListCannotSchedulePurge(string response)
        {
            var manager = CreateFake(directory, response);
            var stack = new Stack<IWork>();
            var crawl = new ManualCrawl(new TestApp(manager), false);
            Fails(() => crawl.Execute(stack, new Result(), CancellationToken.None), FailureKind.InvalidDocuments);
            Assert.AreEqual(0, stack.Count);
            Assert.IsTrue(manager.RecoveryRequired);
            Assert.AreEqual(2, manager.Sent.Count);
        }

        private sealed class FolderStore : UserSetting.Store
        {
            internal int Saves;
            internal FolderStore() : base(null) { }
            public override void Save() { Saves++; }
        }

        [TestMethod]
        public void FolderChangesRejectMissingAndStaleRowsBeforeSavingOrLoading()
        {
            var store = new FolderStore();
            var folder = new UserSetting.TargetFolder { Path = @"C:\Example" };
            Assert.IsTrue(store.TryAddFolder(folder));
            Assert.IsFalse(store.TryAddFolder(new UserSetting.TargetFolder { Path = "c:/EXAMPLE/" }));
            int updates = 0;
            Func<Action> update = () => () => updates++;
            Assert.IsNull(store.ChangeLabel("other", folder.Revision, "x", update));
            var current = store.ChangeLabel("c:/example/", folder.Revision, "new", update);
            Assert.AreEqual("new", store.TargetFolders.Single().Label);
            Assert.IsFalse(store.TryDeleteFolder(folder.Path, folder.Revision));
            Assert.IsTrue(store.TryDeleteFolder(folder.Path, current));
            Assert.IsFalse(store.TryDeleteFolder(folder.Path, current));
            Assert.IsTrue(store.TryAddFolder(new UserSetting.TargetFolder { Path = folder.Path }));
            Assert.IsNull(store.ChangeLabel(folder.Path, current, "stale", update));
            Assert.AreEqual(1, updates);
            Assert.AreEqual(4, store.Saves);
        }

        [TestMethod]
        public void LabelReadFailurePreservesSettingsAndSkipsWrite()
        {
            var manager = CreateFake(directory, Corrupt);
            var app = new TestApp(manager);
            var store = new FolderStore();
            var folder = new UserSetting.TargetFolder { Path = "example", Label = "old" };
            store.TryAddFolder(folder);
            Fails(() => store.ChangeLabel(folder.Path, folder.Revision, "new", app.PrepareDocumentFolderLabels),
                FailureKind.Corrupt);
            Assert.AreEqual("old", store.TargetFolders.Single().Label);
            Assert.AreEqual(1, store.Saves);
            Assert.AreEqual(2, manager.Sent.Count);
        }

        [TestMethod]
        public void FolderSelectionEscapesScriptAndPreservesEmptySelection()
        {
            Assert.IsNull(BrowserForm.FolderArgument(null));
            Assert.IsNull(BrowserForm.FolderArgument(" "));
            var path = @"C:\Example's Folder";
            Assert.AreEqual(path, JToken.Parse(BrowserForm.FolderArgument(path)).ToString());
        }

        [TestMethod]
        public void OpeningResultHandlesMissingFolderAndLaunchFailure()
        {
            string opened = null;
            Action<string> launch = dir => opened = dir;
            foreach (var path in new[] { null, "", "bad\0path", "relative" })
                Assert.IsNotNull(BrowserForm.TryOpenFolder(path, false, p => true, p => true, launch, launch));
            var parent = Path.Combine(Path.GetTempPath(), "Example");
            var file = Path.Combine(parent, "file.txt");
            Assert.IsNotNull(BrowserForm.TryOpenFolder(file, false, p => false, p => true, launch, launch));
            Assert.IsNull(opened);
            Assert.IsNull(BrowserForm.TryOpenFolder(file, false, p => true, p => true, launch, launch));
            Assert.AreEqual(parent, opened);
            Assert.IsNotNull(BrowserForm.TryOpenFolder(file, false, p => true, p => true,
                p => { throw new System.ComponentModel.Win32Exception(2); }, launch));
        }

        private class TestApp : Application
        {
            // 汎用終了処理へ流れた例外はテスト自体を失敗させる。
            public override T ExecuteInExceptionCatcher<T>(Func<T> action) { return action(); }

            public override string ThumbnailDirPath { get { return GM.DBDirPath; } }

            internal TestApp(Manager manager)
            {
                GM = manager;
                Logger = manager.Logger;
                UserSettings = new UserSetting.Store(null);
                Crawler = new Crawler(this);
            }
        }

        private sealed class TestApi : BrowserForm.CefAsyncApi
        {
            public string Notice;
            internal TestApi(Manager manager) { App = new TestApp(manager); }
            internal override void ReportFailure(string message) { Notice = message; }
        }

        private const string Busy = "[[-1,1,0,\"secret system error[32]\"]]";
        private const string Syntax = "[[-63,1,0,\"secret\"]]";
        private const string Body = "[[-79,1,0,\"[Documents.body] failed to decompress secret\"]]";
        [TestMethod]
        public void InvalidSearchNeverLearnsOrSelects()
        {
            var manager = CreateFake(directory);
            var api = new TestApi(manager);
            var query = Query();
            Assert.IsNull(api.Search(null, learning: true));
            Assert.IsNotNull(api.Notice);
            api.Notice = null;
            foreach (var key in query.Keys)
            {
                var invalid = Query();
                invalid.Remove(key);
                Assert.IsNull(api.Search(invalid, learning: true, ignoreError: true));
            }
            query["keyword"] = " ";
            query["body"] = "";
            Assert.IsNull(api.Search(query, learning: true, ignoreError: true));
            Assert.IsNull(api.Notice);
            Assert.AreEqual(1, manager.Sent.Count);
            query["keyword"] = null;
            query["fileName"] = "example";
            Assert.IsTrue(SearchEngine.Condition.IsValidQuery(query));
        }

        private static Dictionary<string, object> Query()
        {
            return new Dictionary<string, object>
            {
                { "keyword", "secret" }, { "folderPath", null }, { "fileName", null },
                { "excludingFileName", null }, { "body", null }, { "updated", null }
            };
        }

        [DataTestMethod]
        [DataRow("[[-35,1,0,\"[normalize][nfkc] failed to allocate checks space\"]]", "メモリ", false)]
        [DataRow(Body, "文書本文", true)]
        [DataRow(Corrupt, "破損", true)]
        [DataRow("[[-79,1,0,\"compress secret\"]]", "圧縮データ", false)]
        [DataRow(Syntax, "検索語", false)]
        [DataRow("[[-22,1,0,\"secret\"]]", "診断ログ", false)]
        [DataRow("[[-1,1,0,\"system error[320]\"]]", "診断ログ", false)]
        public void SearchShowsClassifiedFailure(string response, string text, bool blocked)
        {
            var manager = CreateFake(directory, response);
            var api = new TestApi(manager);
            Assert.IsNull(api.Search(Query()));
            StringAssert.Contains(api.Notice, text);
            Assert.AreEqual(text == "検索語", api.Notice.Contains("検索語"));
            Assert.IsFalse(api.Notice.Contains("secret"));
            Assert.AreEqual(blocked, manager.RecoveryRequired);
            if (response.Contains("320") || response.Contains("-35")) Assert.AreEqual(2, manager.Sent.Count);
            api.Notice = null;
            Assert.IsNull(api.Search(Query(), ignoreError: true));
            Assert.IsNull(api.Notice);
        }

        [DataTestMethod]
        [DataRow(Corrupt, "破損")]
        [DataRow(Body, "文書本文")]
        [DataRow(null, "応答")]
        public void ProbeReportsItsOwnFailure(string response, string reason)
        {
            var manager = CreateFake(directory);
            var replies = new Queue<string>(new[] { Syntax, response });
            manager.Reply = replies.Dequeue;
            var api = new TestApi(manager);
            Assert.IsNull(api.Search(Query()));
            StringAssert.Contains(api.Notice, reason);
            Assert.IsFalse(api.Notice.Contains("検索語"));
        }

        [TestMethod]
        public void BusyReadRetriesOnceWithoutRelearning()
        {
            var manager = CreateFake(directory);
            var replies = new Queue<string>(new[] { One, Busy, Busy });
            manager.Reply = replies.Dequeue;
            var api = new TestApi(manager);
            Assert.IsNull(api.Search(Query(), learning: true));
            StringAssert.Contains(api.Notice, "使用中のプロセス");
            Assert.IsFalse(api.Notice.Contains("破損"));
            Assert.AreEqual(1, manager.Sent.Count(s => s.StartsWith("load")));
            Assert.AreEqual(2, manager.Sent.Count(s => s.StartsWith("select")));
            Assert.IsFalse(manager.RecoveryRequired);
        }

        [TestMethod]
        public void TransientSharingViolationReturnsRealZeroHitsAfterOneLearningWrite()
        {
            var manager = CreateFake(directory);
            var replies = new Queue<string>(new[] { One, Busy, "[[0,1,0],[[[0],[]],[[0],[]],[[0],[]]]]" });
            manager.Reply = replies.Dequeue;
            var api = new TestApi(manager);
            var response = JObject.Parse(api.Search(Query(), learning: true));
            Assert.AreEqual(0L, (long)response["nHits"]);
            Assert.AreEqual(1, manager.Sent.Count(s => s.StartsWith("load")));
            Assert.AreEqual(2, manager.Sent.Count(s => s.StartsWith("select")));
            Assert.IsNull(api.Notice);
        }

        [TestMethod]
        public void LearningFailureIsNotResubmitted()
        {
            var manager = CreateFake(directory, null);
            var api = new TestApi(manager);
            api.AddUserInputLog(DateTime.Now, "secret");
            Assert.IsNull(api.Search(Query(), learning: true));
            StringAssert.Contains(api.Notice, "学習");
            Assert.IsNull(api.Search(Query(), learning: true));
            Assert.AreEqual(1, manager.Sent.Count(s => s.StartsWith("load")));
            Assert.AreEqual(0, api.UserInputLogs.Count);
        }

        [TestMethod]
        public void ChildExitBetweenAttemptsStopsRetry()
        {
            var manager = CreateFake(directory);
            manager.Reply = () => { manager.Dead = true; return Busy; };
            var error = Fails(() => manager.Select(Table.Documents, retryReadOnly: true), FailureKind.Exit);
            StringAssert.Contains(error.Diagnostic, "first=SharingViolation retry=failed");
            Assert.AreEqual(1, manager.Sent.Count(s => s.StartsWith("select")));
        }

        [TestMethod]
        public void TransientSharingViolationRecovers()
        {
            var manager = CreateFake(directory);
            var replies = new Queue<string>(new[] { Busy, Empty });
            manager.Reply = replies.Dequeue;
            Assert.AreEqual(0L, manager.Select(Table.Documents, retryReadOnly: true).SearchResult.NHits);
            Assert.AreEqual(0, replies.Count);
            Assert.IsFalse(manager.RecoveryRequired);
        }

        [TestMethod]
        public void ArbitrarySelectAndLoadAreNeverRetried()
        {
            var manager = CreateFake(directory, Busy);
            Fails(() => manager.Select(Table.Documents), FailureKind.SharingViolation);
            Fails(() => manager.Select(Table.Documents, scorer: "x=1", retryReadOnly: true), FailureKind.SharingViolation);
            Fails(() => Load(manager), FailureKind.SharingViolation);
            Assert.AreEqual(2, manager.Sent.Count(s => s.StartsWith("select")));
            Assert.AreEqual(1, manager.Sent.Count(s => s.StartsWith("load")));
            Assert.IsTrue(manager.RecoveryRequired);
        }

        [TestMethod]
        public void EofPreservesFoldersWithUnknownCounts()
        {
            var manager = CreateFake(directory, null);
            var api = new TestApi(manager);
            foreach (var name in new[] { "one", "two" })
                api.App.UserSettings.TargetFolders.Add(new UserSetting.TargetFolder { Path = name });
            var data = JObject.Parse(api.SearchTargetDirectories());
            Assert.AreEqual(2, data["targetDirectories"].Count());
            Assert.IsTrue(data["fileCounts"].Values().All(x => x.Type == JTokenType.Null));
            StringAssert.Contains((string)data["errorMessage"], "文書数");
            Assert.AreEqual(1, manager.Sent.Count(s => s.StartsWith("select")));
        }

        [TestMethod]
        public void HighlightDistinguishesNoMatchAndUnavailableBody()
        {
            var manager = CreateFake(directory, Empty);
            var api = new TestApi(manager);
            Assert.AreEqual("null", api.GetHighlightedBody("key", "secret", null));
            manager.Reply = () => Body;
            var data = JObject.Parse(api.GetHighlightedBody("key", "secret", null));
            StringAssert.Contains((string)data["errorMessage"], "文書本文");
        }

        [TestMethod]
        public void UnknownCommandErrorIsNotHidden()
        {
            var manager = CreateFake(directory, "[[-999,1,0,\"secret\"]]");
            var api = new TestApi(manager);
            Fails(() => api.Search(Query()), FailureKind.Command);
            Assert.IsNull(api.Notice);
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
        [DataRow("[[0,1,2],[[[-1],[]]]]", FailureKind.InvalidBody)]
        public void InvalidResponseIsNotZeroHits(string response, FailureKind kind)
        {
            var manager = CreateFake(directory, response);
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
        public void UnconfirmedUpdateStopsCurrentSessionWithoutResending(string response, FailureKind kind)
        {
            var manager = CreateFake(directory, response);
            manager.BrokenWrite = response == "write";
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
            Fails(() => CreateFake(directory), FailureKind.DatabaseInUse);
            manager.CloseOnExit();
            CreateFake(directory).Shutdown();
        }

        [DataTestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public void WaitingWriterCannotPassFailedLoadOrPurge(bool purge)
        {
            var manager = CreateFake(directory);
            var inside = new ManualResetEventSlim();
            var release = new ManualResetEventSlim();
            manager.Reply = () => { inside.Set(); release.Wait(2000); return Corrupt; };
            var first = Task.Run(() => Fails(() =>
            {
                if (!purge)
                {
                    Load(manager);
                    return;
                }
                var path = Column.Documents.FILE_PATH;
                var oldRecord = new RecordSet.Record(new[] { path, VColumn.ID, VColumn.KEY },
                    new[] { new RecordSet.Column { Name = path }, new RecordSet.Column { Name = VColumn.ID },
                        new RecordSet.Column { Name = VColumn.KEY } },
                    new JToken[] { new JValue("removed"), new JValue(1L), new JValue("f:existing") });
                var records = new Dictionary<string, RecordSet.Record> { { "f:existing", oldRecord } };
                new DBPurge(new TestApp(manager), false, records).Execute(null, new Result(), CancellationToken.None);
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

        /// <summary>停止完了のタイミングを制御し、実際の監視を開始せずに再開回数を確認する。</summary>
        private sealed class RestartCrawler : Crawler
        {
            /// <summary>再開した回数。</summary>
            internal int Starts { get; private set; }

            /// <summary>停止待ちの常駐クロールを設定する。</summary>
            internal RestartCrawler(Application app, Task running) : base(app)
            {
                AlwaysCrawlState = new CrawlState(running, new CancellationTokenSource());
            }

            /// <summary>再開後も実行中の状態を維持する。</summary>
            public override void StartAlwaysCrawl()
            {
                Starts++;
                AlwaysCrawlState = new CrawlState(new TaskCompletionSource<bool>().Task, new CancellationTokenSource());
            }

            /// <summary>停止完了直後に手動クロールが開始した状態を作る。</summary>
            internal void BeginManualCrawl(Task running)
            {
                ManualCrawlState = new CrawlState(running, new CancellationTokenSource());
            }
        }

        /// <summary>停止待ちの間と再開要求が重なった場合に、二重起動しない。</summary>
        [TestMethod]
        public async Task ResumeWaitsForStopAndStartsOnlyOnce()
        {
            var manager = CreateFake(directory);
            var app = new TestApp(manager);
            app.UserSettings.PlainData.AlwaysCrawlMode = true;
            var running = new TaskCompletionSource<bool>();
            var crawler = new RestartCrawler(app, running.Task);

            // 停止待ちの間は再開しない
            var stopping = crawler.StopAlwaysCrawlIfRunningAsync();
            Assert.IsFalse(stopping.IsCompleted);
            crawler.ResumeAlwaysCrawlIfEnabled();
            Assert.AreEqual(0, crawler.Starts);
            running.SetResult(true);
            await stopping;

            // 停止完了後の同時要求は一つだけ通す
            Parallel.For(0, 16, i => crawler.ResumeAlwaysCrawlIfEnabled());
            Assert.AreEqual(1, crawler.Starts);
            manager.Shutdown();
        }

        /// <summary>停止中の設定変更、手動クロール開始、DB停止を再開直前に確認する。</summary>
        [TestMethod]
        public void ResumeChecksModeManualCrawlAndDatabase()
        {
            var manager = CreateFake(directory);
            var app = new TestApp(manager);
            var crawler = new RestartCrawler(app, Task.FromResult(true));
            crawler.ResumeAlwaysCrawlIfEnabled();
            Assert.AreEqual(0, crawler.Starts);

            // 常駐が有効でも手動クロールと競合させない
            app.UserSettings.PlainData.AlwaysCrawlMode = true;
            var manual = new TaskCompletionSource<bool>();
            crawler.BeginManualCrawl(manual.Task);
            crawler.ResumeAlwaysCrawlIfEnabled();
            Assert.AreEqual(0, crawler.Starts);

            // 手動クロールが完了してもDB停止後は再開しない
            manual.SetResult(true);
            manager.Shutdown();
            crawler.ResumeAlwaysCrawlIfEnabled();
            Assert.AreEqual(0, crawler.Starts);
        }

        private sealed class ObservedCrawler : Crawler
        {
            public FileWatcher Watcher;
            public ObservedCrawler(Application app) : base(app) { }
            internal override FileWatcher CreateFileWatcher()
            {
                Watcher = base.CreateFileWatcher();
                return Watcher;
            }
        }

        [TestMethod]
        public void ResidentFailureDisposesWatcherAndNotifiesOnlyOnce()
        {
            var manager = CreateFake(directory, Corrupt);
            var app = new TestApp(manager);
            app.UserSettings.TargetFolders.Add(new UserSetting.TargetFolder { Path = directory });
            app.UserSettings.PlainData.AlwaysCrawlMode = true;
            var crawler = new ObservedCrawler(app);
            crawler.StartAlwaysCrawl();
            Assert.IsTrue(SpinWait.SpinUntil(() => !crawler.AlwaysCrawlIsRunning, 5000));
            Assert.IsFalse(crawler.Watcher.IsStarted());
            Assert.IsTrue(crawler.TakeBackgroundFailure());
            Assert.IsFalse(crawler.TakeBackgroundFailure());
            Assert.IsTrue(app.UserSettings.AlwaysCrawlMode);
            Assert.IsFalse(crawler.CanStartCrawl);
            crawler.StartAlwaysCrawl();
            Assert.IsFalse(crawler.AlwaysCrawlIsRunning);
            Fails(() => crawler.RunFullCrawlAsync(null).GetAwaiter().GetResult(), FailureKind.PendingReview);
        }

        [TestMethod]
        public void SerializationFailureDoesNotSendAnything()
        {
            var manager = CreateFake(directory);
            var document = new Dictionary<string, object> { { "_key", "existing" } };
            document["secret"] = document;
            Fails(() => DocumentFileUpdate.StoreDocument(manager, document), FailureKind.Prepare);
            CollectionAssert.AreEqual(new[] { "status" }, manager.Sent);
            Assert.IsFalse(manager.RecoveryRequired);
        }

        [TestMethod]
        public void OnlySuccessfulBoundaryReboots()
        {
            var manager = CreateFake(directory);
            var update = new Update(new TestApp(manager));
            var result = new Result { Updated = 198 };
            update.Execute(null, result, CancellationToken.None);
            Assert.AreEqual(1, manager.Starts);
            update.Execute(null, result, CancellationToken.None);
            Assert.AreEqual(2, manager.Starts);
            Assert.AreEqual(200, result.Updated);
            manager.Shutdown();
            CreateFake(directory).Shutdown();
        }

        [TestMethod]
        public void ShutdownSerializesWithSelect()
        {
            var manager = CreateFake(directory);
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
            var manager = CreateFake(directory);
            manager.TimeoutMs = 50;
            manager.Reply = () => { Thread.Sleep(250); return Empty; };
            Fails(() => manager.Select(Table.Documents), FailureKind.Timeout);
            Fails(() => manager.Reboot(), FailureKind.PendingReview);
            Assert.AreEqual(1, manager.Starts);
        }

        [TestMethod]
        public void ReadFailureIsSanitized()
        {
            var manager = CreateFake(directory);
            manager.Reply = () => { throw new IOException("secret"); };
            Fails(() => manager.Select(Table.Documents), FailureKind.Receive);
        }

        [DataTestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public void AbnormalExitPreventsRestart(bool alreadyExited)
        {
            var manager = CreateFake(directory);
            manager.Dead = alreadyExited;
            manager.Stuck = !alreadyExited;
            Fails(() => manager.Reboot(), FailureKind.Exit);
            Assert.AreEqual(!alreadyExited, manager.Sent.Contains("quit"));
            Assert.AreEqual(1, manager.Starts);
            Fails(() => manager.Boot(), FailureKind.PendingReview);
        }

        [TestMethod]
        public void IgnoreChangesRejectStaleRevisionAndKeepLabel()
        {
            var store = new FolderStore();
            var folder = new UserSetting.TargetFolder { Path = @"C:\docs", Label = "work" };
            store.TryAddFolder(folder);
            var updated = store.ChangeIgnoreSettings(folder.Path, folder.Revision, new[] { "*.tmp" }, false);
            Assert.AreEqual("work", updated.Label);
            Assert.IsNull(store.ChangeIgnoreSettings(folder.Path, folder.Revision, new[] { "*" }, false));
            var appended = store.ChangeIgnoreSettings(folder.Path, updated.Revision, new[] { "*.bak" }, true);
            CollectionAssert.AreEqual(new[] { "*.tmp", "*.bak" }, appended.IgnoreSettingLines);
            Assert.IsTrue(store.TryDeleteFolder(folder.Path, appended.Revision));
            store.TryAddFolder(new UserSetting.TargetFolder { Path = folder.Path });
            Assert.IsNull(store.ChangeIgnoreSettings(folder.Path, appended.Revision, new[] { "*" }, true));
        }

        [TestMethod]
        public void SettingsKeepLastGoodVersionAndRejectInvalidData()
        {
            var path = Path.Combine(directory, "settings.json");
            var store = UserSetting.Store.Setup(path);
            store.TryAddFolder(new UserSetting.TargetFolder { Path = @"C:\docs" });
            store.Save();
            var backup = File.ReadAllText(path + ".bak");
            Assert.AreEqual(@"C:\docs", UserSetting.Store.Setup(path).TargetFolders.Single().Path);
            foreach (var invalid in new[] { "", "null", "{\"TargetFolders\":null}", "{\"TargetFolders\":[null]}", "{\"LastBootVersion\":\"bad\"}" })
            {
                File.WriteAllText(path, invalid);
                Assert.ThrowsException<InvalidDataException>(() => UserSetting.Store.Setup(path));
                Assert.AreEqual(invalid, File.ReadAllText(path));
                Assert.AreEqual(backup, File.ReadAllText(path + ".bak"));
            }
            File.Delete(path);
            Assert.ThrowsException<InvalidDataException>(() => UserSetting.Store.Setup(path));
            Assert.IsFalse(File.Exists(path));
        }
    }
}
