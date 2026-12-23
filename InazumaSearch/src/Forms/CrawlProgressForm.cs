using System;
using System.Collections.Generic;
using System.Drawing;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using InazumaSearch.Core.Crawl;
using InazumaSearch.src.Forms;
using Microsoft.WindowsAPICodePack.Taskbar;

namespace InazumaSearch.Forms
{
    public partial class CrawlProgressForm : Form
    {
        private readonly CancellationTokenSource closeCancellation = new CancellationTokenSource();
        private bool crawlFinished;

        protected DateTime StartingTime { get; set; }
        public Core.Application App { get; set; }

        /// <summary>
        /// 処理の中断を要求したときに実行する処理
        /// </summary>
        protected Action CancelRequestingCallback { get; set; }

        /// <summary>
        /// クロール処理が終了したときに実行する処理（完了 or キャンセルは問わない）
        /// </summary>
        protected Action StoppedCallback { get; set; }

        /// <summary>
        /// クロール対象のフォルダパスリスト（nullの場合はすべての検索対象フォルダをクロールする）
        /// </summary>
        public virtual IEnumerable<string> TargetDirPaths { get; set; }

        public CrawlProgressForm()
        {
            InitializeComponent();
        }

        /// <summary>
        /// コンストラクタ
        /// </summary>
        /// <param name="app"></param>
        /// <param name="cancelRequestingCallback">処理の中断を要求したときに実行する処理</param>
        /// <param name="stoppedCallback">クロール処理が終了したときに実行する処理（完了 or キャンセルは問わない）</param>
        public CrawlProgressForm(Core.Application app, Action cancelRequestingCallback = null, Action stoppedCallback = null) : this()
        {
            App = app;
            CancelRequestingCallback = cancelRequestingCallback;
            StoppedCallback = stoppedCallback;
        }


        private void Form_Load(object sender, EventArgs e)
        {
        }


        private async void Form_Shown(object sender, EventArgs e)
        {
            ProgressBar.Enabled = true;
            ProgressBar.Style = ProgressBarStyle.Marquee;

            StartingTime = DateTime.Now;
            timeCounter.Start();

            try
            {
                App.UserSettings.SaveOnCrawl(DateTime.Now, TargetDirPaths);
                await App.Crawler.DisableAlwaysCrawlAutoRebootAsync(ExecuteCrawl);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                App.Logger.Error(ex);
                if (!IsDisposed)
                {
                    Text = "クロール失敗";
                    statusText.Text = "クロールを完了できませんでした。";
                    BtnCancel.Text = "閉じる";
                    var failure = ex as Groonga.Exceptions.GroongaFailure;
                    Core.Util.ShowErrorMessage(this, "クロールを完了できませんでした。\n" + (failure?.Guidance ?? ex.Message));
                }
            }
            finally
            {
                crawlFinished = true;
                closeCancellation.Dispose();
                if (!IsDisposed)
                {
                    timeCounter.Stop();
                    TaskbarManager.Instance.SetProgressState(TaskbarProgressBarState.NoProgress, Handle);
                }
                try
                {
                    if (App.Crawler.CanStartCrawl && App.UserSettings.AlwaysCrawlMode && !App.Crawler.AlwaysCrawlIsRunning
                        && !App.Crawler.ManualCrawlIsRunning)
                        App.Crawler.StartAlwaysCrawl();
                }
                catch (Exception ex) { App.Logger.Error(ex); }
                finally { StoppedCallback?.Invoke(); }
            }

        }

        /// <summary>
        /// クロールのメイン処理を実行
        /// </summary>
        /// <returns></returns>
        private async Task ExecuteCrawl()
        {
            // 常駐クロール中であれば、いったん常駐クロールを停止
            if (App.Crawler.AlwaysCrawlIsRunning)
            {
                await App.Crawler.StopAlwaysCrawlIfRunningAsync(); // 停止完了まで待機
            }

            // 常駐クロール停止待ちの間に閉じられた場合は、手動クロールを開始しない。
            closeCancellation.Token.ThrowIfCancellationRequested();

            // 全体クロール開始
            TaskbarManager.Instance.SetProgressState(TaskbarProgressBarState.Indeterminate, Handle);

            var res = await App.Crawler.RunFullCrawlAsync(TargetDirPaths, (progSender, state) =>
            {
                if (IsDisposed) return;

                switch (state.CurrentStep)
                {
                    case ProgressState.Step.DBRecordListUpBegin:
                        statusText.Text = string.Format("登録済み文書の一覧を取得しています...");
                        break;

                    case ProgressState.Step.RecordUpdateProcessBegin:
                        ProgressBar.Style = ProgressBarStyle.Marquee;
                        TaskbarManager.Instance.SetProgressState(TaskbarProgressBarState.Indeterminate, Handle);
                        statusText.Text = string.Format("文書データ登録中...");
                        break;

                    case ProgressState.Step.RecordUpdateCheckBegin:
                        // 計測が完了している場合、最大値を設定
                        if (state.TotalValue != null)
                        {
                            if (state.CurrentValue > state.TotalValue.Value)
                            {
                                // 計測が完了していても、現在値が最大値を超えている場合は、残り時間不定
                                // （クロール実施中にファイルが新しく追加されると発生する場合がある）
                                ProgressBar.Style = ProgressBarStyle.Marquee;
                                TaskbarManager.Instance.SetProgressState(TaskbarProgressBarState.Indeterminate, Handle);
                            }
                            else
                            {
                                ProgressBar.Style = ProgressBarStyle.Continuous;
                                ProgressBar.Maximum = state.TotalValue.Value;
                                ProgressBar.Value = state.CurrentValue;
                                TaskbarManager.Instance.SetProgressState(TaskbarProgressBarState.Normal, Handle);
                                TaskbarManager.Instance.SetProgressValue(ProgressBar.Value, ProgressBar.Maximum, Handle);
                            }
                        }
                        if (state.TotalValue != null)
                        {
                            statusText.Text = $"文書データ登録中... ({state.CurrentValue} / {state.TotalValue})";
                        }
                        else
                        {
                            statusText.Text = $"文書データ登録中... ({state.CurrentValue})";
                        }
                        break;

                    case ProgressState.Step.PurgeProcessBegin:
                        ProgressBar.Style = ProgressBarStyle.Marquee;
                        TaskbarManager.Instance.SetProgressState(TaskbarProgressBarState.Indeterminate, Handle);
                        statusText.Text = string.Format("存在しない文書データを削除中...");

                        break;

                    case ProgressState.Step.Finish:
                        ProgressBar.Style = ProgressBarStyle.Continuous;

                        // バーに即時反映されるようにするため
                        // Maximumの値を+1→現在値をMaximumと同じ値に設定→現在値を-1減らす→Maximumを-1減らす の順で処理
                        ProgressBar.Maximum++;
                        ProgressBar.Value = ProgressBar.Maximum;
                        ProgressBar.Value--;
                        ProgressBar.Maximum--;

                        TaskbarManager.Instance.SetProgressState(TaskbarProgressBarState.NoProgress, Handle);

                        break;


                }
            }, closeCancellation.Token);

            if (IsDisposed) return;

            // 正常終了時、表示を更新
            if (res.Finished)
            {
                BtnCancel.Text = "閉じる";

                var status = $"完了 (登録: {res.Updated}, スキップ: {res.Skipped}";
                if (res.UpdateFailed > 0)
                {
                    status += $", 登録失敗: {res.UpdateFailed}";

                    // 登録失敗がある場合、イベントログの表示を促す
                    lblInfo.Visible = false;
                    lnkShowEventLog.Visible = true;
                }
                if (res.UnavailableDirectories.Count > 0)
                {
                    status += $", 確認できなかったフォルダ: {res.UnavailableDirectories.Count}";
                    lblInfo.Visible = false;
                    lnkShowEventLog.Visible = true;
                }
                if (res.Deleted > 0)
                {
                    status += $", 削除: {res.Deleted}";
                }
                status += ")";
                statusText.Text = status;

                statusTimeCount.ForeColor = SystemColors.ControlText;
                Text = "クロール完了";
            }


        }

        private void BtnCancel_Click(object sender, EventArgs e)
        {
            Close();
        }

        private void timeCounter_Tick(object sender, EventArgs e)
        {
            var span = DateTime.Now - StartingTime;
            statusTimeCount.Text = string.Format("処理時間: {0}", span.ToString(@"mm\:ss"));
        }

        private void Form_FormClosed(object sender, FormClosedEventArgs e)
        {
            if (!crawlFinished)
            {
                CancelRequestingCallback?.Invoke();
                closeCancellation.Cancel();
            }
        }

        private void lnkShowEventLog_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            var f = new EventLogForm(App);
            f.ShowDialog(this);
        }
    }
}
