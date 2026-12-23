using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using InazumaSearch.Core.Crawl;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Watcher = InazumaSearch.Core.Crawl.FileWatcher;

namespace InazumaSearchUnitTest
{
    [TestClass]
    public class FileWatcherTest
    {
        private sealed class TestWatcher : Watcher
        {
            public TestWatcher(IList<string> paths) : base(NLog.LogManager.GetCurrentClassLogger(), paths) { }
            public int Count { get { return watchers.Count; } }
            public void Add(string key, FileSystemWatcher watcher) { watchers.Add(key, watcher); }
        }

        [TestMethod]
        public async Task ConcurrentBatchesKeepRenamePairsAndAllNotifications()
        {
            var watcher = new TestWatcher(new[] { "a", "b", "c", "d" });
            var producers = Task.Run(() => Parallel.For(0, 4, root =>
            {
                for (int i = 0; i < 2000; ++i)
                {
                    var key = root + "/" + i;
                    watcher.Enqueue(new FileSystemEvent { Path = key, Type = FileSystemEventType.DELETE },
                        new FileSystemEvent { Path = key + "+", Type = FileSystemEventType.UPDATE });
                    watcher.Enqueue(new FileSystemEvent { Path = key + "!", Type = FileSystemEventType.UPDATE });
                }
            }));
            var seen = new HashSet<string>();
            do
            {
                var batch = watcher.TakeEvents();
                if (batch == null) { await Task.Yield(); continue; }
                for (int i = 0; i < batch.Count; i++)
                {
                    Assert.IsTrue(seen.Add(batch[i].Path));
                    if (batch[i].Type == FileSystemEventType.DELETE)
                        Assert.AreEqual(batch[i].Path + "+", batch[i + 1].Path);
                }
            } while (!producers.IsCompleted || watcher.EventQueue.Count > 0);
            await producers;
            Assert.AreEqual(24000, seen.Count);
        }

        [TestMethod]
        public void StopCanBeCalledAgainDuringDisposal()
        {
            var watcher = new TestWatcher(new string[0]);
            var first = new FileSystemWatcher();
            var second = new FileSystemWatcher();
            var disposedCount = 0;
            var stoppingAgain = false;
            first.Disposed += (sender, args) =>
            {
                disposedCount++;
                if (!stoppingAgain)
                {
                    stoppingAgain = true;
                    watcher.Stop();
                }
            };
            second.Disposed += (sender, args) => disposedCount++;
            watcher.Add("first", first);
            watcher.Add("second", second);

            watcher.Stop();
            watcher.Stop();

            Assert.AreEqual(2, disposedCount);
            Assert.IsFalse(watcher.IsStarted());
        }

        [TestMethod]
        public void StartStopAndRestartCanRunConcurrently()
        {
            var directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "InazumaWatcher-" + Guid.NewGuid());
            System.IO.Directory.CreateDirectory(directory);
            var watcher = new TestWatcher(new[] { directory });
            try
            {
                Parallel.For(0, 100, index =>
                {
                    switch (index % 3)
                    {
                        case 0: watcher.Start(); break;
                        case 1: watcher.Stop(); break;
                        default: watcher.Restart(); break;
                    }
                    watcher.IsStarted();
                });
                watcher.Start();
                watcher.Start();
                Assert.AreEqual(1, watcher.Count);
                watcher.Stop();
                Assert.AreEqual(0, watcher.Count);
            }
            finally
            {
                watcher.Stop();
                System.IO.Directory.Delete(directory, true);
            }
        }

        [TestMethod]
        public void RenamePreservesLongRelativePathsAndEventOrder()
        {
            var root = System.IO.Path.GetTempPath().TrimEnd(System.IO.Path.DirectorySeparatorChar);
            using (var source = new FileSystemWatcher(root))
            {
                var watcher = new TestWatcher(new string[0]);
                var relativeDirectory = string.Join(System.IO.Path.DirectorySeparatorChar.ToString(), new string('a', 100), new string('b', 100), new string('c', 100));
                var oldName = System.IO.Path.Combine(relativeDirectory, "old.txt");
                var newName = System.IO.Path.Combine(relativeDirectory, "new.txt");
                var args = new RenamedEventArgs(WatcherChangeTypes.Renamed, root, newName, oldName);
                typeof(Watcher).GetMethod("Watcher_Renamed", BindingFlags.NonPublic | BindingFlags.Instance)
                    .Invoke(watcher, new object[] { source, args });

                Assert.AreEqual(2, watcher.EventQueue.Count);
                Assert.AreEqual(FileSystemEventType.DELETE, watcher.EventQueue[0].Type);
                Assert.AreEqual(FileSystemEventType.UPDATE, watcher.EventQueue[1].Type);
                Assert.AreEqual(Alphaleonis.Win32.Filesystem.Path.Combine(root, oldName), watcher.EventQueue[0].Path);
                Assert.AreEqual(Alphaleonis.Win32.Filesystem.Path.Combine(root, newName), watcher.EventQueue[1].Path);
                Assert.IsTrue(watcher.EventQueue[0].Path.Length > 260);
            }
        }

        [TestMethod]
        public void MissingRootDoesNotDisableOtherWatchers()
        {
            var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString())).FullName;
            var missing = Path.Combine(root, "offline");
            var watcher = new TestWatcher(new[] { missing, root });
            try
            {
                watcher.Start();
                Assert.AreEqual(1, watcher.Count);
                Directory.CreateDirectory(missing);
                watcher.Start();
                Assert.AreEqual(2, watcher.Count);
                CollectionAssert.AreEqual(new[] { missing }, watcher.TakePendingRenameRoots());
            }
            finally
            {
                watcher.Stop();
                Directory.Delete(root, true);
            }
        }
    }
}
