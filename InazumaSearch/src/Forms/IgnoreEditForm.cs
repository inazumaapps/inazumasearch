using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Alphaleonis.Win32.Filesystem;
using InazumaSearch.Core;

namespace InazumaSearch.Forms
{
    public partial class IgnoreEditForm : Form
    {
        public enum EditMode
        {
            /// <summary>
            /// 設定の追加モード
            /// </summary>
            APPEND
            ,
            /// <summary>
            /// 既存設定の編集モード
            /// </summary>
            UPDATE
        }
        private CancellationTokenSource currentCTokenSource = null;

        private readonly EditMode editMode;
        private readonly string baseDirPath;
        private readonly string defaultPattern;
        private readonly InazumaSearch.Core.Application _app;

        private readonly string revision;
        private bool isShown = false;

        /// <summary>
        /// コンストラクタ
        /// </summary>
        public IgnoreEditForm(EditMode editMode, string baseDirPath, string defaultPattern, InazumaSearch.Core.Application app, string revision)
        {
            InitializeComponent();
            this.editMode = editMode;
            this.baseDirPath = baseDirPath;
            this.defaultPattern = defaultPattern;
            _app = app;
            this.revision = revision;
        }

        /// <summary>
        /// ロード時処理
        /// </summary>
        private void IgnoreEditForm_Load(object sender, EventArgs e)
        {
            var originalFolder = _app.UserSettings.FindFolder(baseDirPath, revision);
            if (originalFolder == null)
            {
                Util.ShowErrorMessage(this, "対象フォルダが変更されました。設定を開き直してください。");
                DialogResult = DialogResult.Cancel;
                Close();
                return;
            }
            // モードに応じた初期値を設定
            switch (editMode)
            {
                case EditMode.APPEND:
                    Text = "無視設定の追加";
                    TxtSetting.Text = defaultPattern;
                    break;

                case EditMode.UPDATE:
                    Text = "無視設定の編集";
                    TxtSetting.Text = string.Join("\r\n", originalFolder.IgnoreSettingLines.Concat(new[] { defaultPattern }));
                    break;
            }

            TxtBaseDirPath.Text = baseDirPath;
        }

        /// <summary>
        /// 確定ボタン押下
        /// </summary>
        private void BtnSave_Click(object sender, EventArgs e)
        {
            var inputLines = TxtSetting.Text.Replace("\r", "").Split('\n').Where(line => !string.IsNullOrWhiteSpace(line)).ToArray();
            UserSetting.TargetFolder setting = null;
            try
            {
                if (!_app.InvokeWithProgressFormWithoutAlwaysCrawl(this, "無視設定を反映しています...", () =>
                {
                    _app.GM.EnsureAvailable();
                    setting = _app.UserSettings.ChangeIgnoreSettings(baseDirPath, revision, inputLines, editMode == EditMode.APPEND);
                    if (setting != null)
                        _app.DeleteIgnoredDocumentRecords(IgnoreSetting.Load(baseDirPath, setting.IgnoreSettingLines));
                })) return;
            }
            catch (Groonga.Exceptions.GroongaFailure ex)
            {
                Util.ShowErrorMessage(this, (setting == null ? "無視設定を変更できませんでした。" :
                    "無視設定は保存しましたが、文書の登録解除を確認できませんでした。") + ex.Guidance);
                if (setting != null) DialogResult = DialogResult.OK;
                return;
            }
            catch (Exception ex) when (ex is System.IO.IOException || ex is UnauthorizedAccessException)
            {
                _app.Logger.Error(ex, "無視設定の保存に失敗しました。");
                Util.ShowErrorMessage(this, "設定を保存できませんでした。空き容量とアクセス権を確認してください。");
                return;
            }
            if (setting == null)
            {
                Util.ShowErrorMessage(this, "対象フォルダが変更されました。設定を開き直してください。");
                DialogResult = DialogResult.Cancel;
                Close();
                return;
            }

            DialogResult = DialogResult.OK;
            Close();
        }

        /// <summary>
        /// キャンセルボタン押下
        /// </summary>
        private void BtnCancel_Click(object sender, EventArgs e)
        {
            DialogResult = DialogResult.Cancel;
            Close();
        }

        /// <summary>
        /// 表示後処理
        /// </summary>
        private void IgnoreEditForm_Shown(object sender, EventArgs e)
        {
            isShown = true;

            // スクロールを最下部に移動 (参考: <https://dobon.net/vb/dotnet/control/tbscrolltolast.html>)
            TxtSetting.SelectionStart = TxtSetting.Text.Length;
            TxtSetting.Focus();
            TxtSetting.ScrollToCaret();

            RefreshList(0);
        }

        private void TxtSetting_TextChanged(object sender, EventArgs e)
        {
            if (isShown) RefreshList(500);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            isShown = false;
            currentCTokenSource?.Cancel();
            base.OnFormClosed(e);
        }

        // 以前の検索をUIスレッド上で待たず、最後の編集に対応する結果だけを表示する。
        private async void RefreshList(int delay)
        {
            currentCTokenSource?.Cancel();
            LstPreview.Items.Clear();
            LblSearching.Show();
            using (var source = new CancellationTokenSource())
            {
                currentCTokenSource = source;
                try
                {
                    await Task.Delay(delay, source.Token);
                    var lines = TxtSetting.Text.Replace("\r", "").Split('\n');
                    var setting = IgnoreSetting.Load(baseDirPath, lines);
                    var paths = await Task.Run(() => SearchIgnoredFiles(setting, source.Token), source.Token);
                    if (source.IsCancellationRequested || paths == null) return;
                    foreach (var path in paths) LstPreview.Items.Add(path);
                }
                catch (OperationCanceledException) when (source.IsCancellationRequested) { }
                finally
                {
                    if (currentCTokenSource == source)
                    {
                        currentCTokenSource = null;
                        if (isShown) LblSearching.Hide();
                    }
                }
            }
        }

        /// <summary>
        /// 無視対象ファイルをリストアップする。途中で処理がキャンセルされた場合はnullを返す
        /// </summary>
        protected virtual List<string> SearchIgnoredFiles(IgnoreSetting setting, CancellationToken cToken)
        {
            var paths = new List<string>();
            try
            {
                Util.ApplyAllFiles(_app.Logger, baseDirPath, (path) =>
                {
                    var fileAttrs = File.GetAttributes(path);
                    var isDirectory = fileAttrs.HasFlag(System.IO.FileAttributes.Directory);
                    if (setting.IsMatch(path, isDirectory))
                    {
                        paths.Add(path);
                    }

                    cToken.ThrowIfCancellationRequested();
                });
            }
            catch (OperationCanceledException)
            {
                return null;
            }

            return paths;
        }
        private void lnkPatternHelp_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            var dialog = new IgnorePatternHelpDialog();
            dialog.ShowDialog(this);
        }
    }
}
