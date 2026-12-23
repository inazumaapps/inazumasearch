using System.Collections.Generic;
using System.Linq;
using Alphaleonis.Win32.Filesystem;

namespace InazumaSearch.Core.Crawl
{
    /// <summary>
    /// ファイル監視を行うオブジェクト（常駐クロール時に使用）
    /// </summary>
    public class FileWatcher
    {
        /// <summary>
        /// 検索対象ディレクトリごとのファイル監視オブジェクトを格納したDictionary
        /// </summary>
        protected IDictionary<string, System.IO.FileSystemWatcher> watchers = new Dictionary<string, System.IO.FileSystemWatcher>();

        /// <summary>
        /// ファイルシステムの変更イベントキュー
        /// </summary>
        private List<FileSystemEvent> events = new List<FileSystemEvent>();
        private readonly object eventLock = new object();

        internal IList<FileSystemEvent> EventQueue
        {
            get { lock (eventLock) return events.ToArray(); }
        }

        internal void Enqueue(FileSystemEvent first, FileSystemEvent second = null)
        {
            lock (eventLock)
            {
                events.Add(first);
                if (second != null) events.Add(second);
            }
        }

        // 消費側は切り離した分だけを処理する。名前変更のペアは分割しない。
        internal List<FileSystemEvent> TakeEvents()
        {
            lock (eventLock)
            {
                if (events.Count == 0) return null;
                var batch = events;
                events = new List<FileSystemEvent>();
                return batch;
            }
        }

        private readonly object watcherLock = new object();

        private readonly object renameLock = new object();
        private readonly HashSet<string> pendingRenameRoots = new HashSet<string>(System.StringComparer.OrdinalIgnoreCase);

        // 監視の再起動では消さず、取り出した後に届く通知は次の照合に回す。
        internal string[] TakePendingRenameRoots()
        {
            lock (renameLock)
            {
                var roots = pendingRenameRoots.ToArray();
                pendingRenameRoots.Clear();
                return roots;
            }
        }

        internal bool HasPendingRenameRoots
        {
            get { lock (renameLock) return pendingRenameRoots.Count != 0; }
        }

        protected NLog.Logger logger;
        protected IList<string> targetDirPaths;

        public FileWatcher(NLog.Logger logger, IList<string> targetDirPaths)
        {
            this.logger = logger;
            this.targetDirPaths = targetDirPaths;
        }

        /// <summary>
        /// ファイル監視を開始
        /// </summary>
        public virtual void Start()
        {
            lock (watcherLock)
            {
                if (watchers.Any()) return;

                foreach (var targetDirPath in targetDirPaths)
                {
                    var watcher = new System.IO.FileSystemWatcher(targetDirPath)
                    {
                        NotifyFilter =
                            System.IO.NotifyFilters.LastWrite |
                            System.IO.NotifyFilters.DirectoryName |
                            System.IO.NotifyFilters.FileName |
                            System.IO.NotifyFilters.Security |
                            System.IO.NotifyFilters.Size |
                            System.IO.NotifyFilters.Attributes,
                        Filter = "" // すべてのファイルが対象
                    };

                    watcher.Created += Watcher_Created;
                    watcher.Changed += Watcher_Changed;
                    watcher.Renamed += Watcher_Renamed;
                    watcher.Deleted += Watcher_Deleted;
                    watcher.Error += Watcher_Error;

                    watcher.IncludeSubdirectories = true;

                    // イベントが届く前に登録し、エラー時の停止処理でも解放できるようにする
                    watchers[targetDirPath] = watcher;
                    watcher.EnableRaisingEvents = true;
                }
            }
        }

        /// <summary>
        /// ファイル監視を開始しているかどうか
        /// </summary>
        public virtual bool IsStarted()
        {
            lock (watcherLock)
            {
                return watchers.Any();
            }
        }

        /// <summary>
        /// ファイル監視を再開始（すでにファイル監視を行っていれば停止してから開始する）
        /// </summary>
        public virtual void Restart()
        {
            lock (watcherLock)
            {
                Stop();
                Start();
            }
        }

        /// <summary>
        /// ファイル監視を停止
        /// </summary>
        public virtual void Stop()
        {
            lock (watcherLock)
            {
                // 先に切り離し、停止中に再度Stopが呼ばれても同じ監視を列挙しない
                var stoppingWatchers = watchers.Values.ToArray();
                watchers.Clear();

                foreach (var watcher in stoppingWatchers)
                {
                    watcher.EnableRaisingEvents = false;
                    watcher.Dispose();
                }
            }
        }

        private void Watcher_Deleted(object sender, System.IO.FileSystemEventArgs e)
        {
            logger.Trace("[FileWatcher] Deleted - {0}", e.FullPath);
            var targetType = (Directory.Exists(e.FullPath) ? FileSystemEventTargetType.FOLDER : FileSystemEventTargetType.FILE);
            Enqueue(new FileSystemEvent() { Type = FileSystemEventType.DELETE, Path = e.FullPath, TargetType = targetType });
        }

        private void Watcher_Renamed(object sender, System.IO.RenamedEventArgs e)
        {
            // OldFullPathは内部でSystem.IO.Path.GetPathRootを呼ぶため長いパスで例外になる。
            // 監視ルートと相対名からAlphaFSで組み立てる（サブフォルダ・UNCにも対応）。
            var watcher = (System.IO.FileSystemWatcher)sender;
            var missingOld = string.IsNullOrEmpty(e.OldName);
            var missingNew = string.IsNullOrEmpty(e.Name);
            if (missingOld || missingNew)
            {
                var root = watcher.Path;
                lock (renameLock) pendingRenameRoots.Add(root);
                logger.Warn("[FileWatcher] Incomplete rename in {0} (missing old={1}, new={2})", root, missingOld, missingNew);
                return;
            }

            var oldPath = Path.Combine(watcher.Path, e.OldName);
            var newPath = Path.Combine(watcher.Path, e.Name);
            logger.Trace("[FileWatcher] Renamed - {0} -> {1}", oldPath, newPath);
            var targetType = (Directory.Exists(newPath) ? FileSystemEventTargetType.FOLDER : FileSystemEventTargetType.FILE);
            Enqueue(new FileSystemEvent() { Type = FileSystemEventType.DELETE, Path = oldPath, TargetType = targetType },
                new FileSystemEvent() { Type = FileSystemEventType.UPDATE, Path = newPath, TargetType = targetType });
        }

        private void Watcher_Changed(object sender, System.IO.FileSystemEventArgs e)
        {
            logger.Trace("[FileWatcher] Changed - {0}", e.FullPath);
            var targetType = (Directory.Exists(e.FullPath) ? FileSystemEventTargetType.FOLDER : FileSystemEventTargetType.FILE);
            Enqueue(new FileSystemEvent() { Type = FileSystemEventType.UPDATE, Path = e.FullPath, TargetType = targetType });
        }

        private void Watcher_Created(object sender, System.IO.FileSystemEventArgs e)
        {
            logger.Trace("[FileWatcher] Created - {0}", e.FullPath);
            var targetType = (Directory.Exists(e.FullPath) ? FileSystemEventTargetType.FOLDER : FileSystemEventTargetType.FILE);
            Enqueue(new FileSystemEvent() { Type = FileSystemEventType.UPDATE, Path = e.FullPath, TargetType = targetType });
        }

        private void Watcher_Error(object sender, System.IO.ErrorEventArgs e)
        {
            logger.Warn("[FileWatcher] Error!");
            logger.Warn(e.GetException());

            // エラー発生時はFileSystemWatcherを終了（次の自動再起動を待つ）
            this.Stop();
        }
    }
}
