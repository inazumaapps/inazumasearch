using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace InazumaSearch.Core.Crawl
{
    public partial class Crawler
    {
        /// <summary>
        /// クロール状態をカプセル化したクラス
        /// </summary>
        public class CrawlState : IDisposable
        {
            public virtual Task Task { get; protected set; }
            public virtual CancellationTokenSource CancellationTokenSource { get; protected set; }

            /// <summary>
            /// タスクがまだ実行中かどうか
            /// </summary>
            public virtual bool Running { get { return !Task.IsCompleted; } }

            /// <summary>
            /// コンストラクタ
            /// </summary>
            public CrawlState(Task crawlingTask, CancellationTokenSource ctSource)
            {
                Task = crawlingTask;
                CancellationTokenSource = ctSource;
            }

            /// <summary>
            /// リソースの解放
            /// </summary>
            public void Dispose()
            {
                Task.Dispose();
                CancellationTokenSource.Dispose();
            }
        }

        /// <summary>
        /// ログ出力用オブジェクト
        /// </summary>
        public NLog.Logger Logger { get; protected set; }

        private readonly object crawlStateLock = new object();

        public Core.Application App { get; set; }

        private int backgroundFailurePending;
        public bool TakeBackgroundFailure()
        {
            return Interlocked.Exchange(ref backgroundFailurePending, 0) != 0;
        }

        private volatile bool databaseUpdateRunning;
        public bool CanStartCrawl => !databaseUpdateRunning && (App == null || (App.GM.Booting && !App.GM.RecoveryRequired));

        // UIからの再入と監視タイマーを含め、停止待ちから更新完了まで新たな走査を受け付けない。
        internal bool TryRunDatabaseUpdate(Action update)
        {
            lock (crawlStateLock)
            {
                if (ManualCrawlIsRunning || AlwaysCrawlAutoRebootDisabled) return false;
                databaseUpdateRunning = true;
            }
            try
            {
                StopAlwaysCrawlIfRunningAsync().GetAwaiter().GetResult();
                update?.Invoke();
                return true;
            }
            finally
            {
                lock (crawlStateLock) databaseUpdateRunning = false;
            }
        }

        /// <summary>
        /// 常駐クロール時の進捗報告用オブジェクト
        /// </summary>
        public virtual Progress<ProgressState> AlwaysCrawlProgress { get; set; } = new Progress<ProgressState>();

        /// <summary>
        /// 手動クロールが実行中かどうか
        /// </summary>
        public virtual bool ManualCrawlIsRunning { get { lock (crawlStateLock) return ManualCrawlState != null && ManualCrawlState.Running; } }

        /// <summary>
        /// 常駐クロールが実行中かどうか
        /// </summary>
        public virtual bool AlwaysCrawlIsRunning { get { lock (crawlStateLock) return AlwaysCrawlState != null && AlwaysCrawlState.Running; } }

        /// <summary>
        /// 常駐クロールプロセスの自動再起動停止フラグ
        /// </summary>
        public virtual bool AlwaysCrawlAutoRebootDisabled => databaseUpdateRunning || Volatile.Read(ref autoRebootSuppressions) > 0;
        private int autoRebootSuppressions;

        /// <summary>
        /// 手動クロールの処理状態を表すオブジェクト（一度も実行していない場合はnull）
        /// </summary>
        protected virtual CrawlState ManualCrawlState { get; set; } = null;

        /// <summary>
        /// 常駐クロールの処理状態を表すオブジェクト（一度も実行していない場合はnull）
        /// </summary>
        protected virtual CrawlState AlwaysCrawlState { get; set; } = null;

        /// <summary>
        /// コンストラクタ
        /// </summary>
        public Crawler(Application app)
        {
            Logger = NLog.LogManager.GetLogger(LoggerName.Crawler);

            App = app;
        }

        /// <summary>
        /// 非同期に全体クロール処理の実行を開始する
        /// </summary>
        public virtual async Task<Result> RunFullCrawlAsync(
            IEnumerable<string> targetDirPaths
            , EventHandler<ProgressState> progressChangedCallback = null
            , CancellationToken cancellationToken = default(CancellationToken))
        {
            Task task;
            CancellationTokenSource ctSource;
            var res = new Result() { Finished = false };
            lock (crawlStateLock)
            {
                if (databaseUpdateRunning) throw new InvalidOperationException("データベースの更新中です。");
                if (ManualCrawlIsRunning) throw new InvalidOperationException("すでに手動クロール処理が実行中です。");
                if (AlwaysCrawlIsRunning) throw new InvalidOperationException("手動クロールと常駐クロールを同時に実行しようとしました。");
                cancellationToken.ThrowIfCancellationRequested();
                App?.GM.EnsureAvailable();
                var progress = new Progress<ProgressState>();
                if (progressChangedCallback != null) progress.ProgressChanged += progressChangedCallback;
                ctSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                task = Task.Run(() => ExecuteManualCrawl(targetDirPaths, res, ctSource, progress), ctSource.Token);
                ManualCrawlState = new CrawlState(task, ctSource);
            }
            try
            {
                await task;
                return res;
            }
            finally
            {
                // Stop側の状態確認・Cancelと競合しないように登録を解除する。
                lock (crawlStateLock) ctSource.Dispose();
            }
        }

        protected virtual void ExecuteManualCrawl(IEnumerable<string> targetDirPaths, Result res,
            CancellationTokenSource ctSource, IProgress<ProgressState> progress)
        {
            // 古い画面や停止待ちの間に登録解除されたパスでは一覧取得も削除も行わない。
            if (targetDirPaths != null)
            {
                var selected = targetDirPaths.ToArray();
                var current = new HashSet<string>(App.GetCrawlTargetDirPaths(null), StringComparer.OrdinalIgnoreCase);
                if (selected.Length == 0 || selected.Any(path => !current.Contains(path)))
                    throw new InvalidOperationException("検索対象フォルダが変更されました。もう一度クロール対象を選択してください。");
                targetDirPaths = selected;
            }

            Logger.Info("手動クロール開始");

            Task countTask = null;
            try
            {
                // (1) 登録ファイル数の計測 (別スレッドで並列実行)
                //     ※内部で例外が発生した場合には、ログのみ出力して処理を中断するため注意
                countTask = Task.Run(() =>
                {
                    var workStack = new Stack<IWork>();
                    workStack.Push(new Work.TargetFileCount(App, isBackgroundCrawl: true, targetDirPaths: targetDirPaths));

                    // ワークスタックが空になるまで順次実行
                    while (workStack.Count >= 1)
                    {
                        App.GM.EnsureAvailable();
                        var work = workStack.Pop();
                        work.Execute(workStack, res, ctSource.Token, progress);

                        Thread.Sleep(0); // 他のスレッドに処理を渡す
                        ctSource.Token.ThrowIfCancellationRequested(); // 取り消し判定
                    }

                });

                // (2) メインクロール処理
                {
                    var workStack = new Stack<IWork>();
                    workStack.Push(new Work.ManualCrawl(App, isBackgroundCrawl: false, targetDirPaths: targetDirPaths));

                    // ワークスタックが空になるまで順次実行
                    while (workStack.Count >= 1)
                    {
                        App.GM.EnsureAvailable();
                        var work = workStack.Pop();
                        work.Execute(workStack, res, ctSource.Token, progress);

                        Thread.Sleep(0); // 他のスレッドに処理を渡す
                        ctSource.Token.ThrowIfCancellationRequested(); // 取り消し判定
                    }
                }
            }
            catch (OperationCanceledException)
            {
                Logger.Info("手動クロールをキャンセル");
                return;
            }
            finally
            {
                ctSource.Cancel();
                if (countTask != null)
                {
                    try { countTask.GetAwaiter().GetResult(); }
                    catch (OperationCanceledException) { }
                    catch (Exception ex) { Logger.Warn(ex); }
                }
            }

            Logger.Info("手動クロール完了");

            // 手動クロール処理完了を通知
            ((IProgress<ProgressState>)progress).Report(new ProgressState() { CurrentStep = ProgressState.Step.Finish });
            res.Finished = true;
        }

        /// <summary>
        /// 常駐クロール処理を開始する（処理は別スレッドで非同期に進行）
        /// </summary>
        public virtual void StartAlwaysCrawl()
        {
            lock (crawlStateLock)
            {
                if (AlwaysCrawlIsRunning) throw new InvalidOperationException("すでに常駐クロール処理が実行中です。");
                if (ManualCrawlIsRunning) throw new InvalidOperationException("手動クロールと常駐クロールを同時に実行しようとしました。");
                if (!CanStartCrawl) return;
                var ctSource = new CancellationTokenSource();
                var res = new Result() { Finished = false };
                var task = Task.Factory.StartNew(() => ExecuteAlwaysCrawl(res, ctSource),
                    ctSource.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                AlwaysCrawlState = new CrawlState(task, ctSource);
            }
        }

        /// <summary>設定変更後の再開判定と開始を、手動・常駐クロールの開始処理と排他する。</summary>
        internal void ResumeAlwaysCrawlIfEnabled()
        {
            lock (crawlStateLock)
            {
                // 停止待ちの間に設定やDBの状態が変わった場合、または別の処理が先に開始した場合は再開しない
                if (!App.UserSettings.AlwaysCrawlMode || !CanStartCrawl ||
                    ManualCrawlIsRunning || AlwaysCrawlIsRunning) return;

                StartAlwaysCrawl();
            }
        }

        internal virtual FileWatcher CreateFileWatcher()
        {
            return new FileWatcher(Logger, App.UserSettings.TargetFolders.Select(f => f.Path).OrderBy(p => p).ToList());
        }

        // 常駐ワーカーからのみ呼ぶ。通常のワークや初回走査の結果とは共有しない。
        private void ReconcileRenames(FileWatcher watcher, Dictionary<string, DateTime> scheduled, CancellationToken token)
        {
            foreach (var root in watcher.TakePendingRenameRoots())
            {
                if (!scheduled.ContainsKey(root)) scheduled.Add(root, DateTime.MinValue);
            }

            var now = DateTime.UtcNow;
            foreach (var root in scheduled.Where(pair => pair.Value <= now).Select(pair => pair.Key).ToArray())
            {
                token.ThrowIfCancellationRequested();
                scheduled.Remove(root);
                if (!App.GetCrawlTargetDirPaths(null).Contains(root, StringComparer.OrdinalIgnoreCase)) continue;

                try
                {
                    Logger.Info("改名通知の再照合 - {0}", root);
                    new Work.RenameReconciliation(App, root).Execute(new Stack<IWork>(), new Result(), token, AlwaysCrawlProgress);
                }
                catch (OperationCanceledException) { throw; }
                catch (Groonga.Exceptions.GroongaFailure) when (App.GM.RecoveryRequired) { throw; }
                catch (Exception ex)
                {
                    scheduled[root] = DateTime.UtcNow.AddSeconds(30);
                    Logger.Warn(ex, "改名通知の再照合に失敗。30秒後に再試行 - {0}", root);
                }
            }
        }

        protected virtual void ExecuteAlwaysCrawl(Result res, CancellationTokenSource ctSource)
        {
            Logger.Info("常駐クロール開始");

            // 開始を報告
            ((IProgress<ProgressState>)AlwaysCrawlProgress).Report(new ProgressState() { CurrentStep = ProgressState.Step.AlwaysCrawlBegin });

            var scheduled = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
            var renamePoll = System.Diagnostics.Stopwatch.StartNew();
            var watcherPoll = System.Diagnostics.Stopwatch.StartNew();

            // ワークスタックを初期化
            var workStack = new Stack<IWork>();

            // 最初にフルクロールを実行
            workStack.Push(new Work.ManualCrawl(App, isBackgroundCrawl: true));

            // ファイル監視オブジェクト生成
            var fileWatcher = CreateFileWatcher();

            // メイン処理
            try
            {
                // 監視スタート
                fileWatcher.Start();

                // 無視設定を取得
                var ignoreSettings = App.GetIgnoreSettings();

                while (true)
                {
                    ctSource.Token.ThrowIfCancellationRequested();
                    App.GM.EnsureAvailable();

                    // 通知が続いていても、切断中のルートだけは定期的に監視を再開する。
                    if (watcherPoll.ElapsedMilliseconds >= 5000)
                    {
                        fileWatcher.Start();
                        watcherPoll.Restart();
                    }

                    // 通常通知が途切れなくても、ワークの合間に一定間隔で保留分を処理する。
                    if (renamePoll.ElapsedMilliseconds >= 1000)
                    {
                        ReconcileRenames(fileWatcher, scheduled, ctSource.Token);
                        renamePoll.Restart();
                    }

                    // ファイル変更イベントがあれば、対応するワークを生成
                    var batch = fileWatcher.TakeEvents();
                    if (batch != null)
                    {
                        foreach (var evt in batch)
                        {
                            ctSource.Token.ThrowIfCancellationRequested();

                            if (Logger.IsTraceEnabled)
                            {
                                Logger.Trace("FileSystemEvent: {0} {1} {2}", evt.Type, evt.TargetType, evt.Path);
                            }

                            // イベントの種類に応じたワークを生成
                            IWork work = null;
                            if (evt.Type == FileSystemEventType.UPDATE)
                            {
                                if (evt.TargetType == FileSystemEventTargetType.FILE)
                                {
                                    work = new Work.BackgroundFileCrawl(App, evt.Path, ignoreSettings);
                                }
                                else if (evt.TargetType == FileSystemEventTargetType.FOLDER)
                                {
                                    work = new Work.BackgroundDirectoryCrawl(App, evt.Path, ignoreSettings);
                                }
                            }
                            else if (evt.Type == FileSystemEventType.DELETE)
                            {
                                if (evt.TargetType == null || evt.TargetType == FileSystemEventTargetType.FILE)
                                {
                                    work = new Work.DBDocumentDelete(App, true, evt.Path);

                                }
                                else if (evt.TargetType == FileSystemEventTargetType.FOLDER)
                                {
                                    work = new Work.DBDirectoryDelete(App, true, evt.Path);
                                }
                            }

                            // 処理対象外イベントならスキップ
                            if (work == null) continue;

                            // スタックに登録
                            workStack.Push(work);
                            if (Logger.IsTraceEnabled)
                            {
                                Logger.Trace("Work Push: {0}", work.TraceLogCaption);
                                Logger.Trace("Work Stack ({0}): [{1}]", workStack.Count, string.Join(", ", workStack.Select(w => w.TraceLogCaption)));
                            }
                        }
                    }

                    // ワークキューにワークがあれば、1つ取得して実行
                    if (workStack.Count >= 1)
                    {
                        var nextWork = workStack.Pop();
                        nextWork.Execute(workStack, res, ctSource.Token, AlwaysCrawlProgress);
                        ctSource.Token.ThrowIfCancellationRequested(); // キャンセル受付
                    }
                    else
                    {
                        // ワークが1つも無い状態であれば、進捗を報告した上で、5秒待つ (1秒ごとにキャンセル受け付け)
                        ((IProgress<ProgressState>)AlwaysCrawlProgress).Report(new ProgressState() { CurrentStep = ProgressState.Step.Finish });
                        for (var i = 0; i < 5; i++)
                        {
                            Thread.Sleep(1000);
                            ctSource.Token.ThrowIfCancellationRequested(); // キャンセル受付
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                Logger.Info("常駐クロール終了");
            }
            catch (Exception ex)
            {
                if (App.GM.RecoveryRequired) Interlocked.Exchange(ref backgroundFailurePending, 1);
                Logger.Error(ex, "常駐クロール処理でエラーが発生しました");
            }
            finally
            {
                fileWatcher.Stop();
                ((IProgress<ProgressState>)AlwaysCrawlProgress).Report(new ProgressState() { CurrentStep = ProgressState.Step.AlwaysCrawlEnd });
            }
        }

        /// <summary>
        /// 手動クロール処理が実行中であれば停止（実行中でなければ何もしない）
        /// </summary>
        public virtual async Task StopManualCrawlIfRunningAsync()
        {
            Task task;
            lock (crawlStateLock)
            {
                var state = ManualCrawlState;
                if (state == null || !state.Running) return;
                state.CancellationTokenSource.Cancel();
                task = state.Task;
            }
            try { await task; }
            catch (OperationCanceledException) { }

        }

        /// <summary>
        /// 常駐クロール処理が実行中であれば停止（実行中でなければ何もしない）
        /// </summary>
        public virtual async Task StopAlwaysCrawlIfRunningAsync()
        {
            Task task;
            lock (crawlStateLock)
            {
                var state = AlwaysCrawlState;
                if (state == null || !state.Running) return;
                state.CancellationTokenSource.Cancel();
                task = state.Task;
            }
            try { await task; }
            catch (OperationCanceledException) { }

        }

        /// <summary>
        /// 常駐クロールプロセスの自動再起動を無効化した状態で指定処理を実行する
        /// </summary>
        /// <param name="mainProc">実行する処理</param>
        public virtual void DisableAlwaysCrawlAutoReboot(Action mainProc)
        {
            Interlocked.Increment(ref autoRebootSuppressions);
            try
            {
                mainProc.Invoke();
            }
            finally
            {
                Interlocked.Decrement(ref autoRebootSuppressions);
            }
        }

        /// <summary>
        /// 常駐クロールプロセスの自動再起動を無効化した状態で、指定した非同期処理を実行する
        /// </summary>
        /// <param name="mainProc">実行する処理</param>
        public virtual async Task DisableAlwaysCrawlAutoRebootAsync(Func<Task> mainProc)
        {
            Interlocked.Increment(ref autoRebootSuppressions);
            try
            {
                await mainProc();
            }
            finally
            {
                Interlocked.Decrement(ref autoRebootSuppressions);
            }
        }
    }
}
