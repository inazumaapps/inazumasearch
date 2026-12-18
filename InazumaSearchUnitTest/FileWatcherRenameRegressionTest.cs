// Inazuma Search 1.4.2 / MSTest 2.2.8 / .NET Framework 4.5.2
// 既存の FileWatcherTest.cs はそのまま残す。
// TakePendingRenameRoots は提案する内部 API。変更前にもビルドできるよう反射で呼ぶ。
using System;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using InazumaSearch.Core.Crawl;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Watcher = InazumaSearch.Core.Crawl.FileWatcher;
using APath = Alphaleonis.Win32.Filesystem.Path;

namespace InazumaSearchUnitTest
{
    [TestClass]
    public class FileWatcherRenameRegressionTest
    {
        private string root;
        private FileSystemWatcher source;
        private Watcher watcher;

        [TestInitialize]
        public void SetUp()
        {
            root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(),
                "RenameTest-" + Guid.NewGuid().ToString("N"))).FullName;
            // 実際の通知は有効にしない。引数の欠落と順序を決定的に再現する。
            source = new FileSystemWatcher(root);
            watcher = new Watcher(NLog.LogManager.GetCurrentClassLogger(), new[] { root });
        }

        [TestCleanup]
        public void TearDown()
        {
            if (source != null) source.Dispose();
            if (root != null && Directory.Exists(root)) Directory.Delete(root, true);
        }

        private void Raise(FileSystemWatcher sender, string oldName, string newName)
        {
            // RenamedEventArgs は新名、旧名の順で受け取る。
            var args = new RenamedEventArgs(WatcherChangeTypes.Renamed, sender.Path, newName, oldName);
            Assert.AreEqual(oldName, args.OldName);
            Assert.AreEqual(newName, args.Name);
            var handler = typeof(Watcher).GetMethod("Watcher_Renamed",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(handler);
            try
            {
                handler.Invoke(watcher, new object[] { sender, args });
            }
            catch (TargetInvocationException ex)
            {
                Assert.Fail("Watcher_Renamed threw {0}", ex.InnerException ?? ex);
            }
        }

        private string[] TakeRoots()
        {
            var method = typeof(Watcher).GetMethod("TakePendingRenameRoots",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
                null, Type.EmptyTypes, null);
            Assert.IsNotNull(method, "実装案の internal string[] TakePendingRenameRoots() を確認してください。");
            var roots = method.Invoke(watcher, null) as string[];
            Assert.IsNotNull(roots);
            return roots;
        }

        private void ExpectOneRescan()
        {
            Assert.AreEqual(0, watcher.EventQueue.Count, "欠落通知から通常の削除・更新を作らない");
            CollectionAssert.AreEqual(new[] { root }, TakeRoots());
            Assert.AreEqual(0, TakeRoots().Length, "取得済みの要求が残っている");
        }

        [TestMethod]
        public void MissingNewNameAtLine126RequestsReconciliation()
        {
            Raise(source, @"a\old.txt", null);
            ExpectOneRescan();
        }

        [TestMethod]
        public void MissingOldNameAtLine125RequestsReconciliation()
        {
            File.WriteAllText(Path.Combine(root, "new.txt"), "new");
            Raise(source, null, "new.txt");
            ExpectOneRescan();
        }

        [TestMethod]
        public void BothNamesMissingNeverDeleteRoot()
        {
            Raise(source, null, null);
            ExpectOneRescan();
        }

        [TestMethod]
        public void EmptyNamesNeverBecomeRootEvents()
        {
            Raise(source, "", "new.txt");
            ExpectOneRescan();
            Raise(source, "old.txt", "");
            ExpectOneRescan();
            Raise(source, "", "");
            ExpectOneRescan();
        }

        [TestMethod]
        public void LongOneSidedNotificationsAreCoalesced()
        {
            var prefix = new string('a', 100) + "\\" + new string('b', 100)
                + "\\" + new string('c', 100) + "\\";
            Assert.IsTrue(prefix.Length > 260);
            Raise(source, prefix + "old.txt", null);
            Raise(source, null, prefix + "new.txt");
            ExpectOneRescan();
        }

        [TestMethod]
        public void LaterLossRemainsPendingAfterPreviousBatchWasTaken()
        {
            Raise(source, "old-folder", null);
            var first = TakeRoots();
            Raise(source, null, "new-folder");
            CollectionAssert.AreEqual(new[] { root }, first);
            ExpectOneRescan();
        }

        [TestMethod]
        public void ConcurrentLossIsCoalescedPerRoot()
        {
            var second = Directory.CreateDirectory(Path.Combine(root, "second")).FullName;
            using (var other = new FileSystemWatcher(second))
            {
                watcher = new Watcher(NLog.LogManager.GetCurrentClassLogger(), new[] { root, second });
                Parallel.For(0, 64, i =>
                {
                    if ((i & 1) == 0) Raise(source, "old.txt", null);
                    else Raise(other, null, "new.txt");
                });
                CollectionAssert.AreEquivalent(new[] { root, second }, TakeRoots());
                Assert.AreEqual(0, TakeRoots().Length);
                Assert.AreEqual(0, watcher.EventQueue.Count);
            }
        }

        private void ExpectPair(int offset, string oldName, string newName, FileSystemEventTargetType kind)
        {
            var del = watcher.EventQueue[offset];
            var add = watcher.EventQueue[offset + 1];
            Assert.AreEqual(FileSystemEventType.DELETE, del.Type);
            Assert.AreEqual(APath.Combine(root, oldName), del.Path);
            Assert.AreEqual(FileSystemEventType.UPDATE, add.Type);
            Assert.AreEqual(APath.Combine(root, newName), add.Path);
            Assert.AreEqual<FileSystemEventTargetType?>(kind, del.TargetType);
            Assert.AreEqual<FileSystemEventTargetType?>(kind, add.TargetType);
        }

        [TestMethod]
        public void CompleteFileAndFolderPairsSurviveAnIncompleteEvent()
        {
            Directory.CreateDirectory(Path.Combine(root, "new-folder"));
            File.WriteAllText(Path.Combine(root, "new.txt"), "content");
            Raise(source, "old.txt", "new.txt");
            Raise(source, "unknown", null);
            Raise(source, "old-folder", "new-folder");
            Assert.AreEqual(4, watcher.EventQueue.Count);
            ExpectPair(0, "old.txt", "new.txt", FileSystemEventTargetType.FILE);
            ExpectPair(2, "old-folder", "new-folder", FileSystemEventTargetType.FOLDER);
            CollectionAssert.AreEqual(new[] { root }, TakeRoots());
        }

        [TestMethod]
        public void CompleteLongPairNeedsNoReconciliation()
        {
            var prefix = new string('x', 95) + "\\" + new string('y', 95)
                + "\\" + new string('z', 95) + "\\";
            var oldName = prefix + "old.txt";
            var newName = prefix + "new.txt";
            Raise(source, oldName, newName);
            Assert.AreEqual(2, watcher.EventQueue.Count);
            ExpectPair(0, oldName, newName, FileSystemEventTargetType.FILE);
            Assert.IsTrue(watcher.EventQueue[0].Path.Length > 260);
            Assert.AreEqual(0, TakeRoots().Length);
        }
    }
}
