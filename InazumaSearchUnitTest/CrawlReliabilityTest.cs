using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using InazumaSearch.Core;
using InazumaSearch.Core.Crawl;
using InazumaSearch.Groonga;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;

namespace InazumaSearchUnitTest
{
    [TestClass]
    public class CrawlReliabilityTest
    {
        /// <summary>テキスト抽出に必要な設定だけを初期化する。</summary>
        private class TextApplication : Application
        {
            /// <summary>ユーザー設定ファイルを読み込まずに初期化する。</summary>
            public TextApplication()
            {
                Logger = NLog.LogManager.GetCurrentClassLogger();
                UserSettings = new UserSetting.Store(null);
            }
        }

        /// <summary>末尾のNULだけを除去し、改行とUTF-16の最終文字を保持する。</summary>
        [TestMethod]
        public void ExtractTextIgnoresTrailingNuls()
        {
            var app = new TextApplication();
            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".txt");
            try
            {
                // CP932の末尾にNULが1個または複数ある場合を確認
                var text = "日本語のテキスト\r\n";
                var cp932 = Encoding.GetEncoding(932);
                foreach (var suffix in new[] { "\0", "\0\0" })
                {
                    File.WriteAllText(path, text + suffix, cp932);
                    Assert.AreEqual(text, ((Application.ExtractFileSuccess)app.ExtractFile(path, new[] { "txt" })).Body);
                }

                // BOMなしUTF-16LEの末尾のゼロバイトは文字の一部
                File.WriteAllBytes(path, Encoding.Unicode.GetBytes("ABC"));
                Assert.AreEqual("ABC", ((Application.ExtractFileSuccess)app.ExtractFile(path, new[] { "txt" })).Body);

                // 分割読み込みでも最終バッファの余りや末尾のNULを含めない
                var largeText = new string('A', 10 * 1024 * 1024) + "末尾";
                File.WriteAllText(path, largeText + "\0", Encoding.UTF8);
                var result = (Application.ExtractFileSuccess)app.ExtractFile(path, new[] { "txt" });
                Assert.AreEqual(largeText.Length, result.Body.Length);
                Assert.AreEqual(largeText, result.Body);
            }
            finally
            {
                File.Delete(path);
            }
        }

        [TestMethod]
        public void DisappearingFileOrParentIsSkippedDuringEitherMetadataRead()
        {
            foreach (var exception in new IOException[] { new FileNotFoundException(), new DirectoryNotFoundException() })
            {
                long length;
                DateTime updated;
                Assert.IsFalse(DocumentFileMetadata.TryRead(() => { throw exception; }, () => DateTime.Now,
                    ex => Assert.Fail(), out length, out updated));
                Assert.IsFalse(DocumentFileMetadata.TryRead(() => 12, () => { throw exception; },
                    ex => Assert.Fail(), out length, out updated));
                Assert.IsTrue(DocumentFileMetadata.TryRead(() => 42, () => new DateTime(2026, 1, 1),
                    ex => Assert.Fail(), out length, out updated));
                Assert.AreEqual(42L, length);
            }
        }

        [TestMethod]
        public void InvalidDateHasFallbackButAccessDeniedIsNotSkipped()
        {
            long length;
            DateTime updated;
            var warnings = 0;
            Assert.IsTrue(DocumentFileMetadata.TryRead(() => 42, () => { throw new ArgumentOutOfRangeException(); },
                ex => warnings++, out length, out updated));
            Assert.AreEqual(DateTime.MinValue, updated);
            Assert.AreEqual(1, warnings);
            Assert.ThrowsException<UnauthorizedAccessException>(() => DocumentFileMetadata.TryRead(
                () => { throw new UnauthorizedAccessException(); }, () => DateTime.Now, ex => { }, out length, out updated));
        }

        private static RecordSet.Record Record(long id)
        {
            return new RecordSet.Record(new[] { "_id", "_key", "file_path" }, new[] {
                new RecordSet.Column { Name = "_id" }, new RecordSet.Column { Name = "_key" },
                new RecordSet.Column { Name = "file_path" }
            }, new JToken[] { new JValue(id), new JValue("f:" + id), new JValue(id.ToString()) });
        }

        [DataTestMethod]
        [DataRow(0)]
        [DataRow(999)]
        [DataRow(1000)]
        [DataRow(1001)]
        [DataRow(3501)]
        public void PagesPreserveRecordsAndFolderFilter(int count)
        {
            var calls = 0;
            var next = 1L;
            var filter = "(_key @^ 'f:target') || !(_key @^ 'f:configured')";
            var records = DocumentRecordReader.Read((pageFilter, limit) =>
            {
                calls++;
                Assert.AreEqual(1000, limit);
                Assert.AreEqual("(" + filter + ") && (_id > " + (next - 1) + ")", pageFilter);
                var page = new List<RecordSet.Record>();
                while (next <= count && page.Count < limit) page.Add(Record(next++));
                return page;
            }, filter, CancellationToken.None, () => { });
            Assert.AreEqual(count, records.Count);
            Assert.AreEqual(count / 1000 + 1, calls);
            CollectionAssert.AreEquivalent(Enumerable.Range(1, count).Select(i => "f:" + i).ToArray(), records.Keys.ToArray());
        }

        [TestMethod]
        public void PageFailureAndCancellationNeverReturnPartialResults()
        {
            var calls = 0;
            Assert.ThrowsException<IOException>(() => DocumentRecordReader.Read((filter, limit) =>
            {
                if (++calls == 2) throw new IOException("page failed");
                return Enumerable.Range(1, limit).Select(id => Record(id)).ToList();
            }, null, CancellationToken.None, () => { }));
            using (var cancellation = new CancellationTokenSource())
            {
                calls = 0;
                Assert.ThrowsException<OperationCanceledException>(() => DocumentRecordReader.Read((filter, limit) =>
                {
                    calls++;
                    cancellation.Cancel();
                    return new[] { Record(1) };
                }, null, cancellation.Token, () => { }));
                Assert.AreEqual(1, calls);
            }
        }

        [TestMethod]
        public void CancellationBetweenPagesStopsBeforeNextQuery()
        {
            using (var cancellation = new CancellationTokenSource())
            {
                var calls = 0;
                Assert.ThrowsException<OperationCanceledException>(() => DocumentRecordReader.Read((filter, limit) =>
                {
                    calls++;
                    return Enumerable.Range(1, limit).Select(id => Record(id)).ToList();
                }, null, cancellation.Token, cancellation.Cancel));
                Assert.AreEqual(1, calls);
            }
        }

        [TestMethod]
        public void SparseIdsDoNotSkipRecordsWhenEarlierRowsAreDeleted()
        {
            var rows = Enumerable.Range(1, 1500).Select(i => Record(i * 2L)).ToList();
            var calls = 0;
            var records = DocumentRecordReader.Read((filter, limit) =>
            {
                calls++;
                var cursor = long.Parse(filter.Substring("_id > ".Length));
                if (calls == 2) rows.RemoveAll(record => record.Id <= cursor);
                return rows.Where(record => record.Id > cursor).Take(limit).ToList();
            }, null, CancellationToken.None, () => { });
            Assert.AreEqual(1500, records.Count);
            Assert.AreEqual(2, calls);
            Assert.IsTrue(records.ContainsKey("f:3000"));
        }

        [TestMethod]
        public void InvalidPageOrderIsRejectedInsteadOfLooping()
        {
            Assert.ThrowsException<InvalidOperationException>(() => DocumentRecordReader.Read(
                (filter, limit) => new[] { Record(2), Record(1) }, null, CancellationToken.None, () => { }));
        }

        [TestMethod]
        public void PreCancelledReadDoesNotQueryDatabase()
        {
            using (var cancellation = new CancellationTokenSource())
            {
                cancellation.Cancel();
                Assert.ThrowsException<OperationCanceledException>(() => DocumentRecordReader.Read(
                    (filter, limit) => { Assert.Fail("Must not query"); return null; },
                    null, cancellation.Token, () => { }));
            }
        }

        private sealed class ControlledCrawler : Crawler
        {
            public readonly ManualResetEventSlim Entered = new ManualResetEventSlim();
            public readonly ManualResetEventSlim Release = new ManualResetEventSlim();
            public readonly ManualResetEventSlim CancellationObserved = new ManualResetEventSlim();
            public int Started;
            public bool Fail;
            public ControlledCrawler() : base(null) { }
            protected override void ExecuteManualCrawl(IEnumerable<string> paths, Result result,
                CancellationTokenSource cancellation, IProgress<ProgressState> progress)
            {
                ExecuteControlled(result, cancellation);
            }
            protected override void ExecuteAlwaysCrawl(Result result, CancellationTokenSource cancellation)
            {
                ExecuteControlled(result, cancellation);
            }
            private void ExecuteControlled(Result result, CancellationTokenSource cancellation)
            {
                Interlocked.Increment(ref Started);
                Entered.Set();
                while (!Release.Wait(5))
                    if (cancellation.IsCancellationRequested) CancellationObserved.Set();
                if (Fail) throw new IOException("worker failed");
                result.Finished = !cancellation.IsCancellationRequested;
            }
        }

        [TestMethod]
        public async Task ConcurrentManualStartsHaveExactlyOneWorker()
        {
            var crawler = new ControlledCrawler();
            using (var attempted = new CountdownEvent(20))
            {
                var attempts = Enumerable.Range(0, 20).Select(i => Task.Run(async () =>
                {
                    var task = crawler.RunFullCrawlAsync(null);
                    attempted.Signal();
                    try { await task; return true; }
                    catch (InvalidOperationException) { return false; }
                })).ToArray();
                try
                {
                    Assert.IsTrue(attempted.Wait(10000));
                    Assert.IsTrue(crawler.Entered.Wait(5000));
                    Assert.AreEqual(1, crawler.Started);
                    Assert.IsTrue(crawler.ManualCrawlIsRunning);
                    Assert.IsFalse(crawler.TryRunDatabaseUpdate(() => Assert.Fail()));
                    Assert.ThrowsException<InvalidOperationException>(() => crawler.StartAlwaysCrawl());
                }
                finally { crawler.Release.Set(); }
                Assert.AreEqual(1, (await Task.WhenAll(attempts)).Count(success => success));
            }
        }

        [TestMethod]
        public async Task CancellationCleanupRemainsBusyAndAllowsRestartAfterCompletion()
        {
            var crawler = new ControlledCrawler();
            var operation = crawler.RunFullCrawlAsync(null);
            try
            {
                Assert.IsTrue(crawler.Entered.Wait(5000));
                var stopping = crawler.StopManualCrawlIfRunningAsync();
                Assert.IsTrue(crawler.CancellationObserved.Wait(5000));
                Assert.IsFalse(stopping.IsCompleted);
                Assert.IsTrue(crawler.ManualCrawlIsRunning);
                await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => crawler.RunFullCrawlAsync(null));
                crawler.Release.Set();
                await stopping;
                Assert.IsFalse((await operation).Finished);
                Assert.IsFalse(crawler.ManualCrawlIsRunning);
                Assert.IsTrue((await crawler.RunFullCrawlAsync(null)).Finished);
            }
            finally { crawler.Release.Set(); await operation; }
        }

        [TestMethod]
        public async Task FailureAndPreCancelledStartDoNotBlockNextCrawl()
        {
            var crawler = new ControlledCrawler { Fail = true };
            crawler.Release.Set();
            await Assert.ThrowsExceptionAsync<IOException>(() => crawler.RunFullCrawlAsync(null));
            Assert.IsFalse(crawler.ManualCrawlIsRunning);
            crawler.Fail = false;
            using (var cancellation = new CancellationTokenSource())
            {
                cancellation.Cancel();
                await Assert.ThrowsExceptionAsync<OperationCanceledException>(() => crawler.RunFullCrawlAsync(null, cancellationToken: cancellation.Token));
            }
            Assert.AreEqual(1, crawler.Started);
            Assert.IsTrue((await crawler.RunFullCrawlAsync(null)).Finished);
        }

        [TestMethod]
        public async Task BackgroundCrawlExcludesManualCrawlUntilStopped()
        {
            var crawler = new ControlledCrawler();
            crawler.StartAlwaysCrawl();
            try
            {
                Assert.IsTrue(crawler.Entered.Wait(5000));
                await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => crawler.RunFullCrawlAsync(null));
                var stopping = crawler.StopAlwaysCrawlIfRunningAsync();
                Assert.IsTrue(crawler.CancellationObserved.Wait(5000));
                Assert.IsTrue(crawler.AlwaysCrawlIsRunning);
                crawler.Release.Set();
                await stopping;
                Assert.IsTrue((await crawler.RunFullCrawlAsync(null)).Finished);
            }
            finally { crawler.Release.Set(); await crawler.StopAlwaysCrawlIfRunningAsync(); }
        }

        [TestMethod]
        public async Task DatabaseUpdateWaitsForWatcherAndExcludesOtherWorkers()
        {
            var crawler = new ControlledCrawler();
            crawler.StartAlwaysCrawl();
            try
            {
                Assert.IsTrue(crawler.Entered.Wait(5000));
                var update = Task.Run(() => crawler.TryRunDatabaseUpdate(() =>
                {
                    Assert.IsFalse(crawler.AlwaysCrawlIsRunning);
                    Assert.IsFalse(crawler.CanStartCrawl);
                    Assert.IsTrue(crawler.AlwaysCrawlAutoRebootDisabled);
                    Assert.IsFalse(crawler.TryRunDatabaseUpdate(() => Assert.Fail()));
                    crawler.StartAlwaysCrawl();
                    Assert.IsFalse(crawler.AlwaysCrawlIsRunning);
                    Assert.ThrowsException<InvalidOperationException>(() => crawler.RunFullCrawlAsync(null).GetAwaiter().GetResult());
                }));
                Assert.IsTrue(crawler.CancellationObserved.Wait(5000));
                Assert.IsFalse(update.IsCompleted);
                crawler.Release.Set();
                Assert.IsTrue(await update);
                Assert.ThrowsException<IOException>(() => crawler.TryRunDatabaseUpdate(() => { throw new IOException(); }));
                Assert.IsTrue(crawler.CanStartCrawl);
            }
            finally { crawler.Release.Set(); await crawler.StopAlwaysCrawlIfRunningAsync(); }
        }

        [TestMethod]
        public async Task AutoRebootIsDisabledBeforeDelegateStartsAndRestoredOnFailure()
        {
            var crawler = new ControlledCrawler();
            await Assert.ThrowsExceptionAsync<IOException>(() => crawler.DisableAlwaysCrawlAutoRebootAsync(() =>
            {
                Assert.IsTrue(crawler.AlwaysCrawlAutoRebootDisabled);
                throw new IOException();
            }));
            Assert.IsFalse(crawler.AlwaysCrawlAutoRebootDisabled);
            var pending = new TaskCompletionSource<bool>();
            Assert.IsTrue(new Crawler.CrawlState(pending.Task, new CancellationTokenSource()).Running);
            pending.SetResult(true);
        }

        [TestMethod]
        public async Task OverlappingSuppressionEndsOnlyAfterLastCaller()
        {
            var crawler = new ControlledCrawler();
            var a = new TaskCompletionSource<bool>();
            var b = new TaskCompletionSource<bool>();
            var first = crawler.DisableAlwaysCrawlAutoRebootAsync(() => a.Task);
            var second = crawler.DisableAlwaysCrawlAutoRebootAsync(() => b.Task);
            a.SetResult(true);
            await first;
            Assert.IsTrue(crawler.AlwaysCrawlAutoRebootDisabled);
            b.SetResult(true);
            await second;
            Assert.IsFalse(crawler.AlwaysCrawlAutoRebootDisabled);
        }
    }
}
