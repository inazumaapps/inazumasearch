using System;
using System.Windows.Forms;
using Alphaleonis.Win32.Filesystem;
using InazumaSearch.Forms;

namespace InazumaSearch
{
    public class ApplicationContext : System.Windows.Forms.ApplicationContext
    {
        /// <summary>
        /// コンストラクタ
        /// </summary>
        public ApplicationContext(
              string htmlDirPath
            , bool showBrowser = true
            , bool appDebugMode = false
            , int remoteDebuggingPort = 0
        ) : base()
        {
            // アプリケーション生成
            var app = new Core.Application
            {
                DebugMode = appDebugMode,
                HtmlDirPath = htmlDirPath,
                RemoteDebuggingPort = remoteDebuggingPort
            };

            // ロガー用にログディレクトリパスを設定
            NLog.GlobalDiagnosticsContext.Set("LogDirPath", app.LogDirPath);
            // ログパスを設定
            var nlogConfPath =
                Path.Combine(System.Windows.Forms.Application.StartupPath, "nlogconf", (app.DebugMode ? @"Debug.config" : @"Release.config"));
            NLog.LogManager.Configuration = new NLog.Config.XmlLoggingConfiguration(nlogConfPath);

            // Inazuma Searchアプリケーションクラスの起動
            if (!StartApplication(app))
            {
                Environment.Exit(0);
                return;
            }

            // メインコンポーネントの生成
            var comp = new MainComponent(app);

            // 通知アイコンをアプリケーションのstaticプロパティに設定
            Core.Application.NotifyIcon = comp.NotifyIcon;

            // 常駐クロールモードであれば、通知アイコンを表示する
            if (app.UserSettings.AlwaysCrawlMode)
            {
                Core.Application.NotifyIcon.Visible = true;
            }

            // メインフォームの生成（画面には表示しない）
            var mainForm = new BackgroundMainForm();
            mainForm.SetMainComponent(comp);
            mainForm.Show();
            mainForm.Hide();

            // ブラウザの立ち上げ
            if (showBrowser)
            {
                comp.StartBrowser();
            }
        }

        /// <summary>DBを開けないとき、終了せずに再試行や別のDBの作成を選べるようにする。</summary>
        private static bool StartApplication(Core.Application app)
        {
            var createNew = false;
            while (true)
            {
                string message;
                try { return app.Boot(createNew); }
                catch (Groonga.Exceptions.GroongaFailure ex)
                {
                    message = ex.Guidance;
                }
                catch (Exception ex) when (ex is System.IO.IOException || ex is UnauthorizedAccessException ||
                    ex is System.IO.InvalidDataException || ex is Newtonsoft.Json.JsonException)
                {
                    message = "起動時に設定やデータを読み書きできませんでした。\n" +
                        "他のアプリによる使用、アクセス権、空き容量を確認してください。\n" + ex.Message;
                }

                switch (AskDatabaseRecovery(message))
                {
                    case DialogResult.Retry:
                        createNew = false;
                        break;
                    case DialogResult.Yes:
                        createNew = true;
                        break;
                    default:
                        return false;
                }
            }
        }

        /// <summary>新規作成は確認後にのみ進め、既存のDBや検索対象のファイルは削除しない。</summary>
        private static DialogResult AskDatabaseRecovery(string message)
        {
            using (var dialog = new Form
            {
                Text = "検索データベースを開けませんでした",
                FormBorderStyle = FormBorderStyle.FixedDialog,
                StartPosition = FormStartPosition.CenterScreen,
                MaximizeBox = false, MinimizeBox = false, AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(14)
            })
            {
                var layout = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false };
                layout.Controls.Add(new Label { Text = message, UseMnemonic = false, AutoSize = true, MaximumSize = new System.Drawing.Size(480, 0) });
                var buttons = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
                var retry = new Button { Text = "再試行", AutoSize = true, DialogResult = DialogResult.Retry };
                var create = new Button { Text = "新しいDBを作成...", AutoSize = true };
                var cancel = new Button { Text = "終了", AutoSize = true, DialogResult = DialogResult.Cancel };
                create.Click += (sender, args) =>
                {
                    if (MessageBox.Show(dialog, "元の検索データベースを残し、別のフォルダに空の検索データベースを作成します。\n" +
                        "検索対象フォルダの設定は引き継ぎます。検索するには再度クロールが必要です。\n" +
                        "文書を開いた履歴や検索候補の学習内容は引き継がれません。\n\n新しく作成しますか？",
                        "検索データベースの新規作成", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                        MessageBoxDefaultButton.Button2) == DialogResult.Yes)
                        dialog.DialogResult = DialogResult.Yes;
                };
                buttons.Controls.AddRange(new Control[] { retry, create, cancel });
                layout.Controls.Add(buttons);
                dialog.Controls.Add(layout);
                dialog.AcceptButton = retry;
                dialog.CancelButton = cancel;
                return dialog.ShowDialog();
            }
        }
    }
}
