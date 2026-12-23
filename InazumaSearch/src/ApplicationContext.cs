using System;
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
            bool bootSuccess;
            try { bootSuccess = app.Boot(); }
            catch (Groonga.Exceptions.GroongaFailure ex)
            {
                Core.Util.ShowErrorMessage(ex.Guidance);
                bootSuccess = false;
            }
            catch (Exception ex) when (ex is System.IO.IOException || ex is UnauthorizedAccessException ||
                ex is System.IO.InvalidDataException || ex is Newtonsoft.Json.JsonException)
            {
                Core.Util.ShowErrorMessage("起動時に設定やデータを読み書きできませんでした。\n" +
                    "他のアプリによる使用、アクセス権、空き容量を確認してから再起動してください。\n" +
                    "設定ファイル：" + app.UserSettingPath + "\n" + ex.Message);
                bootSuccess = false;
            }
            if (!bootSuccess)
            {
                Environment.Exit(0);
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
    }
}
