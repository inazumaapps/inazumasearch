using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using InazumaSearch.Core;
using InazumaSearch.Core.Crawl;
using InazumaSearch.Core.Crawl.Work;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using FixtureManager = InazumaSearchUnitTest.SymbolIndexMigrationTest.FixtureManager;

namespace InazumaSearchUnitTest
{
    [TestClass]
    public class RenameReconciliationTest
    {
        // 実際の常駐ループを使い、OS からの Created / Deleted などは受け付けない。
        private sealed class TestCrawler : Crawler
        {
            internal readonly FileWatcher Watcher;
            internal TestCrawler(Application app) : base(app)
            {
                Watcher = new FileWatcher(Logger, new string[0]);
            }
            internal void Cancel() => AlwaysCrawlState.CancellationTokenSource.Cancel();
            internal override FileWatcher CreateFileWatcher() => Watcher;
        }

        private sealed class TestApplication : Application
        {
            internal TestApplication(FixtureManager manager, string directory)
            {
                Logger = NLog.LogManager.GetCurrentClassLogger();
                GM = manager;
                UserSettings = new UserSetting.Store(Path.Combine(directory, "settings.json"));
                Crawler = new TestCrawler(this);
                ThumbnailDirPath = directory;
            }

            internal bool RejectText;
            public override ExtractFileResult ExtractFile(string path, IEnumerable<string> textExtNames)
            {
                if (RejectText) return new ExtractFileFailed { ErrorMessage = "文字コード判定失敗" };
                return base.ExtractFile(path, textExtNames);
            }

            public override string ThumbnailDirPath { get; }
            public override List<string> GetExtractableExtNames() => new List<string> { "txt" };
        }

        private sealed class CrawlProgress : Progress<ProgressState>
        {
            internal readonly AutoResetEvent Idle = new AutoResetEvent(false);
            internal int Scans;
            internal Action AfterSnapshot;
            internal Action<string> AfterUpdate;

            protected override void OnReport(ProgressState state)
            {
                if (state.CurrentStep == ProgressState.Step.RecordUpdateProcessBegin)
                {
                    Scans++;
                    AfterSnapshot?.Invoke();
                }
                if (state.CurrentStep == ProgressState.Step.RecordUpdateEnd) AfterUpdate?.Invoke(state.Path);
                if (state.CurrentStep == ProgressState.Step.Finish) Idle.Set();
            }
        }

        private string directory;
        private string root;
        private FixtureManager db;
        private TestApplication app;
        private FileSystemWatcher sender;
        private readonly CrawlProgress progress = new CrawlProgress();

        [TestInitialize]
        public void Initialize()
        {
            directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "RenameDB-" + Guid.NewGuid())).FullName;
            root = Directory.CreateDirectory(Path.Combine(directory, "watch")).FullName;
            Directory.CreateDirectory(At("A"));
            Directory.CreateDirectory(At("B"));
            sender = new FileSystemWatcher(root);
            db = new FixtureManager(directory);
            db.Start();
            db.CreateSchemaV1();
            db.UpgradeSchemaTo(3);
            db.UpgradeSchemaTo(4);
            app = new TestApplication(db, directory);
            app.UserSettings.TargetFolders.Add(new UserSetting.TargetFolder
            {
                Path = root, Type = UserSetting.TargetFolderType.DocumentFile,
                IgnoreSettingLines = new List<string> { "ignored.txt", "ignored-folder/" }
            });
            app.Crawler.AlwaysCrawlProgress = progress;
        }

        [TestCleanup]
        public void Cleanup()
        {
            if (app != null) app.Crawler.StopAlwaysCrawlIfRunningAsync().GetAwaiter().GetResult();
            progress.Idle.Dispose();
            ReleaseFileHandles();
            sender?.Dispose();
            if (db != null && db.Booting) db.Shutdown();
            if (directory != null && Directory.Exists(directory)) Alphaleonis.Win32.Filesystem.Directory.Delete(directory, true);
        }

        // Wine Mono で AlphaFS の読み取り後に残るファイルハンドルを移動・後始末の前に解放する。
        private static void ReleaseFileHandles()
        {
            if (Type.GetType("Mono.Runtime") == null) return;
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        private string At(string relative) => Path.Combine(root, relative);

        private void Raise(string oldName, string newName)
        {
            var args = new RenamedEventArgs(WatcherChangeTypes.Renamed, root, newName, oldName);
            typeof(FileWatcher).GetMethod("Watcher_Renamed", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(((TestCrawler)app.Crawler).Watcher, new object[] { sender, args });
        }

        private void WaitForIdle(int scans)
        {
            Assert.IsTrue(progress.Idle.WaitOne(TimeSpan.FromSeconds(20)), "常駐クロールの完了待ちがタイムアウト");
            Assert.IsTrue(app.Crawler.AlwaysCrawlIsRunning);
            Assert.AreEqual(scans, progress.Scans);
            ReleaseFileHandles();
        }

        private void AssertKeys(params string[] paths)
        {
            var records = db.Select(Table.Documents, limit: -1).SearchResult.Records;
            CollectionAssert.AreEquivalent(paths.Select(Util.MakeDocumentFileKey).ToArray(),
                records.Select(r => (string)r.Key).ToArray());
        }

        private long AssertHit(string body, string path)
        {
            var hits = db.Select(Table.Documents, query: body, matchColumns: new[] { "body" }, limit: -1).SearchResult;
            Assert.AreEqual(1L, hits.NHits, body);
            var record = hits.Records.Single();
            Assert.AreEqual(Util.MakeDocumentFileKey(path), record.Key);
            Assert.AreEqual(path, record.GetTextValue("file_path"));
            return record.Id;
        }

        [TestMethod]
        public void RegionChangeKeepsIndexAvailableAndRecognizesLegacyKey()
        {
            var previous = Thread.CurrentThread.CurrentCulture;
            var path = At("Index.txt");
            var turkish = System.Globalization.CultureInfo.GetCultureInfo("tr-TR");
            try
            {
                Thread.CurrentThread.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("ja-JP");
                File.WriteAllText(path, "apricot");
                app.Crawler.RunFullCrawlAsync(null).GetAwaiter().GetResult();
                var id = AssertHit("apricot", path);
                Thread.CurrentThread.CurrentCulture = turkish;
                Assert.AreEqual("f:c:\\index\\", Util.MakeDocumentDirKeyPrefix(@"C:\Index"));
                Assert.AreEqual(1, app.Crawler.RunFullCrawlAsync(null).GetAwaiter().GetResult().Skipped);
                Assert.AreEqual(id, AssertHit("apricot", path));
                Assert.IsFalse(db.RecoveryRequired);

                // 旧トルコ語環境で作成した行を別の地域で更新しても重複させない。
                Thread.CurrentThread.CurrentCulture = previous;
                var legacyDir = Directory.CreateDirectory(At("Items")).FullName;
                var legacy = Path.Combine(legacyDir, "Item.txt");
                File.WriteAllText(legacy, "coconut");
                db.Load(new[] { new Dictionary<string, object> {
                    { "_key", "f:" + legacy.ToLower(turkish) }, { "file_path", legacy }
                } }, Table.Documents);
                Assert.AreEqual(1, app.Crawler.RunFullCrawlAsync(null).GetAwaiter().GetResult().Updated);
                Assert.AreEqual(2L, db.Select(Table.Documents, limit: 0).SearchResult.NHits);
                Assert.AreEqual(1L, db.Select(Table.Documents, filter: Util.DocumentFilter(legacyDir, true)).SearchResult.NHits);
                Assert.AreEqual(1L, db.Select(Table.Documents, filter: Util.DocumentFilter(legacy, false)).SearchResult.NHits);
                File.Delete(legacy);
                Assert.AreEqual(1, app.Crawler.RunFullCrawlAsync(null).GetAwaiter().GetResult().Deleted);
                AssertKeys(path);
            }
            finally { Thread.CurrentThread.CurrentCulture = previous; }
        }

        [TestMethod]
        public void RemovedFolderCannotBeCrawledFromOldSelectionOrQueuedUpdate()
        {
            var file = At("private.txt");
            File.WriteAllText(file, "private");
            var pending = new Stack<IWork>();
            var result = new Result();
            new BackgroundFileCrawl(app, file, app.GetIgnoreSettings()).Execute(pending, result, CancellationToken.None);
            var store = app.UserSettings;
            var revision = store.TargetFolders.Single().Revision;
            CollectionAssert.AreEqual(new[] { root }, store.ResolveCrawlSelection(new[] { revision }));
            Assert.IsTrue(store.TryDeleteFolder(root, revision));
            Assert.ThrowsException<InvalidOperationException>(() =>
                app.Crawler.RunFullCrawlAsync(new[] { root }).GetAwaiter().GetResult());
            Assert.IsFalse(db.RecoveryRequired);
            var other = Directory.CreateDirectory(Path.Combine(directory, "other")).FullName;
            Assert.IsTrue(store.TryAddFolder(new UserSetting.TargetFolder { Path = other, Type = UserSetting.TargetFolderType.DocumentFile }));
            Assert.ThrowsException<InvalidOperationException>(() =>
                app.Crawler.RunFullCrawlAsync(new[] { other, root }).GetAwaiter().GetResult());
            Assert.IsTrue(store.TryAddFolder(new UserSetting.TargetFolder { Path = root, Type = UserSetting.TargetFolderType.DocumentFile }));
            Assert.IsNull(store.ResolveCrawlSelection(new[] { revision }));
            Assert.IsNull(store.ResolveCrawlSelection(new string[0]));
            pending.Pop().Execute(pending, result, CancellationToken.None);
            AssertKeys();
            Assert.AreEqual(1, app.Crawler.RunFullCrawlAsync(new[] { root }).GetAwaiter().GetResult().Updated);
            AssertHit("private", file);
        }

        [TestMethod]
        public void SameSizeChangeWithinSecondUpdatesBodyAndThenSkips()
        {
            var path = At("quick.txt");
            var time = new DateTime(2026, 1, 1, 10, 10, 10, 100, DateTimeKind.Utc);
            File.WriteAllText(path, "apricot");
            File.SetLastWriteTimeUtc(path, time);
            app.Crawler.RunFullCrawlAsync(null).GetAwaiter().GetResult();
            AssertHit("apricot", path);
            File.WriteAllText(path, "coconut");
            File.SetLastWriteTimeUtc(path, time.AddMilliseconds(500));
            Assert.AreEqual(1, app.Crawler.RunFullCrawlAsync(null).GetAwaiter().GetResult().Updated);
            AssertHit("coconut", path);
            Assert.AreEqual(0L, db.Select(Table.Documents, query: "apricot", matchColumns: new[] { "body" }).SearchResult.NHits);
            Assert.AreEqual(1, app.Crawler.RunFullCrawlAsync(null).GetAwaiter().GetResult().Skipped);
        }

        [TestMethod]
        public void MissingNewNameMovesFileAcrossDirectories()
        {
            var oldPath = At(@"A\old.txt");
            var newPath = At(@"B\new.txt");
            var sibling = At(@"A\stay.txt");
            File.WriteAllText(oldPath, "tangerine");
            File.WriteAllText(sibling, "pineapple");
            app.Crawler.StartAlwaysCrawl();
            WaitForIdle(1);
            AssertHit("tangerine", oldPath);
            var id = AssertHit("pineapple", sibling);

            File.Move(oldPath, newPath);
            Raise(@"A\old.txt", null);
            WaitForIdle(2);
            AssertKeys(newPath, sibling);
            AssertHit("tangerine", newPath);
            Assert.AreEqual(id, AssertHit("pineapple", sibling));
        }

        [TestMethod]
        public void MissingOldNameMovesFolderAndHonorsExclusions()
        {
            Directory.CreateDirectory(At(@"A\old\sub"));
            Directory.CreateDirectory(At(@"A\old\ignored-folder"));
            var doc = At(@"A\old\sub\doc.txt");
            File.WriteAllText(doc, "strawberry");
            File.WriteAllText(At(@"A\old\another.txt"), "blueberry");
            File.WriteAllText(At(@"A\old\ignored.txt"), "excluded");
            File.WriteAllText(At(@"A\old\ignored-folder\hidden.txt"), "excluded");
            File.WriteAllText(At(@"A\old\sub\unsupported.bin"), "excluded");
            app.Crawler.StartAlwaysCrawl();
            WaitForIdle(1);
            AssertHit("strawberry", doc);
            AssertKeys(doc, At(@"A\old\another.txt"));

            Directory.Move(At(@"A\old"), At(@"B\new"));
            Raise(null, @"B\new");
            WaitForIdle(2);
            AssertKeys(At(@"B\new\sub\doc.txt"), At(@"B\new\another.txt"));
            AssertHit("strawberry", At(@"B\new\sub\doc.txt"));
            AssertHit("blueberry", At(@"B\new\another.txt"));
        }

        [TestMethod]
        public void MoveOutAndBackPreservesOtherRootsAndUnconfiguredKeys()
        {
            var other = Directory.CreateDirectory(Path.Combine(directory, "other")).FullName;
            app.UserSettings.TargetFolders.Add(new UserSetting.TargetFolder
            {
                Path = other, Type = UserSetting.TargetFolderType.DocumentFile
            });
            var outside = Path.Combine(directory, "outside.txt");
            var oldPath = At("old.txt");
            var newPath = At("new.txt");
            File.WriteAllText(oldPath, "cranberry");
            app.Crawler.StartAlwaysCrawl();
            WaitForIdle(1);
            AssertHit("cranberry", oldPath);

            // 実体のないレコードを初回走査後に置き、削除範囲の広がりを検出する。
            var otherKey = Path.Combine(other, "keep.txt");
            var adjacent = Path.Combine(directory, "watch2", "keep.txt");
            var unconfigured = Path.Combine(directory, "unconfigured.txt");
            db.Load(new[] { otherKey, adjacent, unconfigured }.Select(path => new Dictionary<string, object>
            {
                { "_key", Util.MakeDocumentFileKey(path) }, { "file_path", path }
            }).ToList(), Table.Documents);

            File.Move(oldPath, outside);
            Raise("old.txt", null);
            WaitForIdle(2);
            AssertKeys(otherKey, adjacent, unconfigured);

            File.Move(outside, newPath);
            Raise(null, "new.txt");
            WaitForIdle(3);
            AssertKeys(newPath, otherKey, adjacent, unconfigured);
            AssertHit("cranberry", newPath);
        }

        [TestMethod]
        public void ContinuousEventsAllowReconciliationAndStop()
        {
            var watcher = ((TestCrawler)app.Crawler).Watcher;
            app.Crawler.StartAlwaysCrawl();
            WaitForIdle(1);
            using (var stop = new ManualResetEventSlim())
            {
                var producer = System.Threading.Tasks.Task.Run(() =>
                {
                    do
                    {
                        watcher.Enqueue(new FileSystemEvent { Type = FileSystemEventType.DELETE,
                            TargetType = FileSystemEventTargetType.FILE, Path = At("missing.txt") });
                    } while (!stop.Wait(25));
                });
                try
                {
                    Raise(null, "new.txt");
                    Assert.IsTrue(SpinWait.SpinUntil(() => Volatile.Read(ref progress.Scans) >= 2,
                        TimeSpan.FromSeconds(20)));
                    Assert.IsTrue(app.Crawler.StopAlwaysCrawlIfRunningAsync().Wait(TimeSpan.FromSeconds(20)));
                    Assert.IsFalse(app.Crawler.AlwaysCrawlIsRunning);
                }
                finally
                {
                    stop.Set();
                    producer.GetAwaiter().GetResult();
                }
            }
        }

        [TestMethod]
        public void DeleteEventsForUnregisteredFileKeepDatabaseAvailable()
        {
            var doc = At("doc.txt");
            File.WriteAllText(doc, "apricot");
            app.Crawler.StartAlwaysCrawl();
            WaitForIdle(1);
            AssertHit("apricot", doc);

            // 未登録のファイルと登録済みのファイルの削除通知を処理
            File.Delete(doc);
            var watcher = ((TestCrawler)app.Crawler).Watcher;
            var temp = At("missing.tmp");
            File.WriteAllText(temp, "scratch");
            File.Delete(temp);
            watcher.Enqueue(new FileSystemEvent { Type = FileSystemEventType.DELETE,
                TargetType = FileSystemEventTargetType.FILE, Path = temp },
                new FileSystemEvent { Type = FileSystemEventType.DELETE,
                TargetType = FileSystemEventTargetType.FILE, Path = doc });
            WaitForIdle(1);

            // DB を止めずに登録済みの文書だけを削除したことを確認
            Assert.IsFalse(db.RecoveryRequired);
            AssertKeys();

            File.WriteAllText(doc, "raspberry");
            watcher.Enqueue(new FileSystemEvent { Type = FileSystemEventType.UPDATE,
                TargetType = FileSystemEventTargetType.FILE, Path = doc });
            WaitForIdle(1);
            AssertHit("raspberry", doc);

            // 同じパスへの再作成後に遅れて届いた削除通知では消さない。
            File.Delete(doc);
            File.WriteAllText(doc, "raspberry");
            watcher.Enqueue(new FileSystemEvent { Type = FileSystemEventType.DELETE,
                TargetType = FileSystemEventTargetType.FILE, Path = doc });
            WaitForIdle(1);
            AssertHit("raspberry", doc);
        }

        [TestMethod]
        public async System.Threading.Tasks.Task ManualCrawlRetriesUnregisteredUtf16AndSkipsUnchangedRecord()
        {
            var doc = At("memo.txt");
            File.WriteAllText(doc, "日本語 apricot", System.Text.Encoding.Unicode);
            app.RejectText = true;
            Assert.AreEqual(1, (await app.Crawler.RunFullCrawlAsync(new[] { root })).UpdateFailed);
            AssertKeys();
            app.RejectText = false;
            Assert.AreEqual(1, (await app.Crawler.RunFullCrawlAsync(new[] { root })).Updated);
            AssertHit("apricot", doc);
            Assert.AreEqual(1, (await app.Crawler.RunFullCrawlAsync(new[] { root })).Skipped);
        }

        [TestMethod]
        public void BurstAndAnotherMoveDuringScanTakeTwoScans()
        {
            var oldPath = At("old.txt");
            var next = At("next.txt");
            var final = At("final.txt");
            File.WriteAllText(oldPath, "raspberry");
            app.Crawler.StartAlwaysCrawl();
            WaitForIdle(1);
            AssertHit("raspberry", oldPath);

            File.Move(oldPath, next);
            progress.AfterUpdate = path =>
            {
                if (path != next) return;
                ReleaseFileHandles();
                File.Move(next, final);
                Raise(null, "final.txt");
            };
            for (var i = 0; i < 32; i++)
            {
                Raise("old.txt", null);
                Raise(null, "next.txt");
            }
            WaitForIdle(2);
            WaitForIdle(3);
            AssertKeys(final);
            AssertHit("raspberry", final);
        }

        [TestMethod]
        public void RecreatedFileSurvivesPurge()
        {
            var oldPath = At("old.txt");
            var next = At("next.txt");
            File.WriteAllText(oldPath, "blackberry");
            app.Crawler.StartAlwaysCrawl();
            WaitForIdle(1);
            File.Move(oldPath, next);
            progress.AfterUpdate = path =>
            {
                if (path == next) File.WriteAllText(oldPath, "watermelon");
            };
            Raise("old.txt", null);
            WaitForIdle(2);
            AssertKeys(oldPath, next);
            AssertHit("blackberry", next);
            AssertHit("watermelon", oldPath);
        }

        [TestMethod]
        public void UnavailableRootPreservesKeysAndRetriesAfterRecovery()
        {
            var oldPath = At("old.txt");
            var next = At("next.txt");
            var offline = Path.Combine(directory, "offline");
            File.WriteAllText(oldPath, "apricot");
            app.Crawler.StartAlwaysCrawl();
            WaitForIdle(1);
            Directory.Move(root, offline);
            Raise("old.txt", null);
            WaitForIdle(2);
            AssertHit("apricot", oldPath);
            Directory.Move(offline, root);
            File.Move(oldPath, next);
            WaitForIdle(2); // 復旧後も直ちに再試行しない。
            for (var i = 0; i < 8 && progress.Scans == 2; i++)
                Assert.IsTrue(progress.Idle.WaitOne(TimeSpan.FromSeconds(15)));
            Assert.AreEqual(3, progress.Scans);
            AssertKeys(next);
            AssertHit("apricot", next);
        }

        [TestMethod]
        public void LongRelativePathMovesWithCompleteAndIncompleteNotifications()
        {
            var relative = new string('a', 95) + "\\" + new string('b', 95) + "\\" + new string('c', 95);
            var folder = Alphaleonis.Win32.Filesystem.Path.Combine(root, relative);
            Alphaleonis.Win32.Filesystem.Directory.CreateDirectory(folder);
            var oldPath = Alphaleonis.Win32.Filesystem.Path.Combine(folder, "old.txt");
            var next = Alphaleonis.Win32.Filesystem.Path.Combine(folder, "next.txt");
            var middle = Alphaleonis.Win32.Filesystem.Path.Combine(folder, "middle.txt");
            File.WriteAllText(At("seed.txt"), "pinecone");
            Alphaleonis.Win32.Filesystem.File.Move(At("seed.txt"), oldPath);
            app.Crawler.StartAlwaysCrawl();
            WaitForIdle(1);
            AssertHit("pinecone", oldPath);
            Alphaleonis.Win32.Filesystem.File.Move(oldPath, middle);
            Raise(relative + @"\old.txt", relative + @"\middle.txt");
            WaitForIdle(1);
            AssertKeys(middle);
            AssertHit("pinecone", middle);
            Alphaleonis.Win32.Filesystem.File.Move(middle, next);
            Raise(relative + @"\middle.txt", null);
            WaitForIdle(2);
            AssertKeys(next);
            AssertHit("pinecone", next);
        }

        [TestMethod]
        public void CaseOnlyChangeRefreshesStoredPath()
        {
            var oldPath = At("lowercase.txt");
            var next = At("LowerCase.txt");
            File.WriteAllText(oldPath, "cinnamon");
            app.Crawler.StartAlwaysCrawl();
            WaitForIdle(1);
            AssertHit("cinnamon", oldPath);
            File.Move(oldPath, At("temp.txt"));
            File.Move(At("temp.txt"), next);
            Raise("lowercase.txt", null);
            WaitForIdle(2);
            AssertKeys(next);
            AssertHit("cinnamon", next);
        }

        [TestMethod]
        public void RemovedRootIsNotReconciled()
        {
            var oldPath = At("old.txt");
            File.WriteAllText(oldPath, "mango");
            app.Crawler.StartAlwaysCrawl();
            WaitForIdle(1);
            File.Move(oldPath, At("new.txt"));
            app.UserSettings.TargetFolders.Clear();
            Raise("old.txt", null);
            WaitForIdle(1);
            AssertKeys(oldPath);
            AssertHit("mango", oldPath);
        }

        [TestMethod]
        public void CancellationDuringUpdateStopsBeforePurge()
        {
            var oldPath = At("old.txt");
            var next = At("next.txt");
            File.WriteAllText(oldPath, "coconut");
            app.Crawler.StartAlwaysCrawl();
            WaitForIdle(1);
            File.Move(oldPath, next);
            progress.AfterUpdate = path => ((TestCrawler)app.Crawler).Cancel();
            Raise("old.txt", null);
            Assert.IsTrue(SpinWait.SpinUntil(() => !app.Crawler.AlwaysCrawlIsRunning, TimeSpan.FromSeconds(20)));
            Assert.AreEqual(2, progress.Scans);
            AssertKeys(oldPath, next);
        }

        private void NotifyDeleted(string relative)
        {
            var args = new FileSystemEventArgs(WatcherChangeTypes.Deleted, root, relative);
            typeof(FileWatcher).GetMethod("Watcher_Deleted", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(((TestCrawler)app.Crawler).Watcher, new object[] { sender, args });
        }

        [TestMethod]
        public void DeleteAfterSnapshotDoesNotStopDatabase()
        {
            var path = At("registered.txt");
            File.WriteAllText(path, "apricot");
            Assert.AreEqual(1, app.Crawler.RunFullCrawlAsync(null).GetAwaiter().GetResult().Updated);
            ReleaseFileHandles();
            progress.AfterSnapshot = () =>
            {
                File.Delete(path);
                NotifyDeleted("registered.txt");
            };
            app.Crawler.StartAlwaysCrawl();
            Assert.IsTrue(SpinWait.SpinUntil(() => progress.Idle.WaitOne(0) || db.RecoveryRequired,
                TimeSpan.FromSeconds(20)));
            Assert.IsFalse(db.RecoveryRequired);
            AssertKeys();
        }

        [TestMethod]
        public void MissingRootKeepsIndexUntilManualRetry()
        {
            var path = At("registered.txt");
            File.WriteAllText(path, "apricot");
            app.Crawler.RunFullCrawlAsync(null).GetAwaiter().GetResult();
            ReleaseFileHandles();
            var offline = Path.Combine(directory, "offline");
            Directory.Move(root, offline);
            var result = app.Crawler.RunFullCrawlAsync(null).GetAwaiter().GetResult();
            Assert.AreEqual(0, result.Deleted);
            Assert.IsTrue(result.UnavailableDirectories.Contains(root));
            AssertHit("apricot", path);
            Directory.Move(offline, root);
            File.Delete(path);
            Assert.AreEqual(1, app.Crawler.RunFullCrawlAsync(null).GetAwaiter().GetResult().Deleted);
            AssertKeys();
        }

        [TestMethod]
        public void ParentDeleteCoversOnlyItsOwnDescendants()
        {
            File.WriteAllText(At(@"A\book.txt"), "apple");
            var keep = At(@"B\keep.txt");
            File.WriteAllText(keep, "pear");
            app.Crawler.StartAlwaysCrawl();
            WaitForIdle(1);
            Directory.Move(At("A"), Path.Combine(directory, "outside"));
            NotifyDeleted("A");
            WaitForIdle(1);
            AssertKeys(keep);
        }

        [TestMethod]
        public void LabelStartingWithFilePrefixIsNotPurgedAsADocument()
        {
            app.UserSettings.TargetFolders.Single().Label = "f:資料";
            File.WriteAllText(At("keep.txt"), "keep");
            app.Crawler.RunFullCrawlAsync(null).GetAwaiter().GetResult();
            var result = app.Crawler.RunFullCrawlAsync(null).GetAwaiter().GetResult();
            Assert.IsTrue(result.Finished);
            Assert.AreEqual(0, result.Deleted);
            Assert.IsFalse(db.RecoveryRequired);
            var labels = db.Select(Table.Documents, outputColumns: new[] { "folder_labels" },
                filter: "file_path != ''").SearchResult.Records.Single()["folder_labels"];
            CollectionAssert.Contains((object[])labels, "f:資料");
        }

        [TestMethod]
        public void IgnoredFileCannotReturnFromQueuedWorkOrSurviveFullCrawl()
        {
            var file = At("private.txt");
            var stale = At("stale.txt");
            File.WriteAllText(file, "queue");
            File.WriteAllText(stale, "stale");
            var pending = new Stack<IWork>();
            var result = new Result();
            new BackgroundFileCrawl(app, file, app.GetIgnoreSettings()).Execute(pending, result, CancellationToken.None);
            Assert.AreEqual(1, pending.Count);
            var folder = app.UserSettings.TargetFolders.Single();
            var updated = app.UserSettings.ChangeIgnoreSettings(root, folder.Revision,
                new[] { "private.txt", "stale.txt" }, false);
            app.DeleteIgnoredDocumentRecords(IgnoreSetting.Load(root, updated.IgnoreSettingLines));
            pending.Pop().Execute(pending, result, CancellationToken.None);
            AssertKeys();

            // 以前の版で無視対象が残った場合も、再走査で取り除く。
            db.Load(new[] { new Dictionary<string, object> {
                { "_key", Util.MakeDocumentFileKey(stale) }, { "file_path", stale }
            } }, Table.Documents);
            AssertKeys(stale);
            app.Crawler.RunFullCrawlAsync(null).GetAwaiter().GetResult();
            AssertKeys();
            Assert.IsTrue(File.Exists(stale));
        }

        [TestMethod]
        public void StaleRecordIdCannotDeleteReplacement()
        {
            var path = At("replacement.txt");
            File.WriteAllText(path, "banana");
            app.Crawler.RunFullCrawlAsync(null).GetAwaiter().GetResult();
            var id = AssertHit("banana", path);
            var key = Util.MakeDocumentFileKey(path);
            Assert.IsFalse(db.DeleteDocumentIfCurrent(key, id + 1));
            Assert.AreEqual(id, AssertHit("banana", path));
            Assert.IsTrue(db.DeleteDocumentIfCurrent(key, id));
            Assert.IsFalse(db.DeleteDocumentIfCurrent(key, id));
            AssertKeys();
        }
    }
}
