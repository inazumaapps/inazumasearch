using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using Alphaleonis.Win32.Filesystem;
using CommandLine;
using Hnx8.ReadJEnc;
using InazumaSearch.Core.Crawl;
using InazumaSearch.Forms;
using MimeKit;
using Semver;

namespace InazumaSearch.Core
{
    /// <summary>
    /// Inazuma Searchのメイン処理を担当するクラス
    /// </summary>
    public partial class Application
    {
        #region staticプロパティ

        /// <summary>
        /// 起動中のブラウザ一覧
        /// </summary>
        public static List<BrowserForm> BootingBrowserForms { get; set; } = new List<BrowserForm>();

        /// <summary>
        /// 通知アイコン。画面の初期化完了時に設定される。システム全体で必ず1つしか存在しない (static)
        /// </summary>
        public static NotifyIcon NotifyIcon { get; set; }

        #endregion

        /// <summary>
        /// デバッグモード
        /// </summary>
        public bool DebugMode { get; set; } = false;

        /// <summary>DB更新ダイアログの重複実行を防ぐフラグ（UIスレッドで操作）</summary>
        public bool SymbolIndexMigrationIsRunning { get; private set; }

        /// <summary>
        /// HTMLフォルダのパス
        /// </summary>
        public string HtmlDirPath { get; set; }

        /// <summary>
        /// Chromiumのリモートデバッグポート
        /// </summary>
        public int RemoteDebuggingPort { get; set; } = 0;

        /// <summary>
        /// ログ出力用オブジェクト
        /// </summary>
        public NLog.Logger Logger { get; protected set; }

        /// <summary>
        /// ユーザー設定
        /// </summary>
        public UserSetting.Store UserSettings { get; protected set; }

        /// <summary>
        /// Groonga制御用オブジェクト
        /// </summary>
        public Groonga.Manager GM { get; protected set; }

        /// <summary>
        /// 対応しているすべてのフォーマットリスト
        /// </summary>
        public IList<Format> Formats { get; protected set; } = new List<Format>();

        /// <summary>
        /// クローラ
        /// </summary>
        public Core.Crawl.Crawler Crawler { get; protected set; }

        /// <summary>
        /// ハッシュ生成を行うオブジェクト。サムネイル画像パスの生成に使用
        /// </summary>
        public HashAlgorithm HashProvider { get; set; } = new SHA1CryptoServiceProvider();

        /// <summary>
        /// イベントログ（新しいログほど後ろに追加されている）
        /// </summary>
        public List<EventLog> EventLogs { get; protected set; } = new List<EventLog>();

        #region 特殊パスの取得

        /// <summary>
        /// 文書DBディレクトリのパス
        /// </summary>
        public virtual string DBDirPath
        {
            get
            {
                if (UserSettings.DocumentDBDirPath != null)
                {
                    return UserSettings.DocumentDBDirPath;
                }
                else
                {
                    return ApplicationEnvironment.DefaultDBDirPath;
                }
            }
        }

        /// <summary>
        /// サムネイルディレクトリのパス
        /// </summary>
        public virtual string ThumbnailDirPath
        {
            get
            {
                if (ApplicationEnvironment.DataDirPath != null)
                {
                    return Path.Combine(ApplicationEnvironment.DataDirPath, "thumbnail");
                }

                if (ApplicationEnvironment.IsPortableMode())
                {
                    return Path.Combine(System.Windows.Forms.Application.StartupPath, @"..\data\thumbnail");
                }
                else
                {
                    return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Inazuma Search\thumbnail");
                }
            }
        }
        /// <summary>
        /// ログディレクトリのパス
        /// </summary>
        public virtual string LogDirPath
        {
            get
            {
                if (ApplicationEnvironment.DataDirPath != null)
                {
                    return Path.Combine(ApplicationEnvironment.DataDirPath, "log");
                }

                if (ApplicationEnvironment.IsPortableMode())
                {
                    return Path.Combine(System.Windows.Forms.Application.StartupPath, @"..\data\log");
                }
                else
                {
                    return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Inazuma Search\log");
                }
            }
        }

        /// <summary>
        /// ユーザー設定ファイルディレクトリのパス
        /// </summary>
        public virtual string UserSettingDirPath
        {
            get
            {
                if (ApplicationEnvironment.DataDirPath != null)
                {
                    return ApplicationEnvironment.DataDirPath;
                }

                if (ApplicationEnvironment.IsPortableMode())
                {
                    return Path.Combine(System.Windows.Forms.Application.StartupPath, @"..\data");
                }
                else
                {
                    return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Inazuma Search");
                }
            }
        }

        /// <summary>
        /// ユーザー設定ファイルのパス
        /// </summary>
        public virtual string UserSettingPath { get { return Path.Combine(UserSettingDirPath, @"UserSettings.json"); } }

        /// <summary>
        /// スタートアップフォルダに配置するショートカットのパス
        /// </summary>
        public virtual string StartupShortcutPath { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), @"Inazuma Search.lnk"); } }

        #endregion

        /// <summary>
        /// イベントログを追加
        /// </summary>
        public virtual void AddEventLog(EventLog log)
        {
            // イベントログ表示側と同時に触らないようにロック
            lock (EventLogs)
            {
                EventLogs.Add(log);

                // 1,000件を超えた場合は古いものを切り捨てる
                if (EventLogs.Count > 1000)
                {
                    EventLogs.RemoveAt(0);
                }
            }
        }

        /// <summary>
        /// 対応している拡張子のリストを取得 ("txt" 形式で取得する)
        /// </summary>
        /// <returns></returns>
        public virtual List<string> GetExtractableExtNames()
        {
            var ret = new List<string>();
            foreach (var format in Formats)
            {
                ret.AddRange(format.Extensions);
            }
            return ret;
        }

        /// <summary>
        /// 対応フォーマット一覧を更新
        /// </summary>
        public void RefreshFormats()
        {
            // テキストファイルとユーザー指定の拡張子を先に登録し、既定形式を追加
            var formats = new List<Format>();
            formats.Add(new Format("text", "テキストファイル", new[] { "txt" }));
            foreach (var ext in UserSettings.TextExtensions)
            {
                formats.Add(new Format("text", ext.Label, new[] { ext.ExtName }));
            }
            formats.AddRange(Format.ALL_DEFAULT_FORMATS);
            Formats = formats;
        }

        /// <summary>
        /// アプリケーションの起動 (進捗ダイアログを表示する場合があるため、UIスレッドで立ち上げる必要がある)
        /// </summary>
        /// <returns>正常に起動したかどうか。falseを返した場合はアプリケーションを終了</returns>
        public virtual bool Boot()
        {
            // ロガー初期化
            Logger = NLog.LogManager.GetLogger("Application");

            // ログ出力
            Logger.Info("アプリケーション起動中...");

            // ユーザー設定の読み込み
            try { UserSettings = UserSetting.Store.Setup(UserSettingPath); }
            catch (Exception ex) when (ex is System.IO.IOException || ex is System.IO.InvalidDataException ||
                ex is UnauthorizedAccessException || ex is Newtonsoft.Json.JsonException)
            {
                Logger.Error(ex, "ユーザー設定を読み込めません。");
                Util.ShowErrorMessage("設定ファイルを読み込めないため起動を中止します。\n" + UserSettingPath +
                    "\n\nファイルのアクセス権と内容を確認してください。破損している場合は設定フォルダを退避し、" +
                    "正常なバックアップ（UserSettings.json.bak など）があれば UserSettings.json にコピーして再起動してください。");
                return false;
            }

            // Groongaの起動 (Groongaが存在しなければ終了)
            GM = new Groonga.Manager(DBDirPath, LogDirPath, DebugMode);
            if (!File.Exists(GM.GroongaExePath))
            {
                Util.ShowErrorMessage("groonga.exeが見つかりませんでした。");
                Quit();
                return false;
            }
            GM.Boot();

            // 対応フォーマット一覧の更新
            RefreshFormats();

            // クローラの初期化
            Crawler = new Crawler(this);

            // 現在DBのスキーマバージョンを取得 (DBが存在しない場合は0)
            var schemaVer = GM.GetSchemaVersion();
            var firstBoot = schemaVer == 0;

            // 現在DBのスキーマバージョンが、アプリケーションが要求するスキーマバージョンより高い場合はエラーとして終了
            if (schemaVer > Groonga.Manager.AppSchemaVersion)
            {
                Util.ShowErrorMessage(string.Format("このバージョンのInazuma Searchが最新バージョンではないため、データベースを読み込むことができません。\n最新バージョンのInazuma Searchを使用してください。"));
                Quit();
                return false;
            }

            // 前回中断した索引切り替えを、検索・クロール開始前に復旧する
            if (GM.ObjectExist(Groonga.Manager.SymbolIndexBuilding) || GM.ObjectExist(Groonga.Manager.SymbolIndexBackup))
            {
                try
                {
                    RunDatabaseUpdate(null, "データベースの更新状態を確認しています...", GM.RecoverSymbolIndexMigration);
                }
                catch (Exception ex)
                {
                    Logger.Error(ex, "データベースの復旧に失敗しました。");
                    Util.ShowErrorMessage("データベースの更新状態を復旧できませんでした。\n文書情報を保護するため、アプリケーションを終了します。");
                    Quit();
                    return false;
                }
            }

            // 現在DBのスキーマバージョンが、アプリケーションが要求するスキーマバージョンより低い場合は
            // DBの新規作成orアップグレード処理を実行


            if (firstBoot || schemaVer < Groonga.Manager.RequiredSchemaVersion)
            {
                var reCrawlRequired = false;
                var msg = firstBoot ? "データベースを作成しています。しばらくお待ちください..." : "データベースを更新しています。しばらくお待ちください...";
                RunDatabaseUpdate(null, msg, () => GM.SetupSchema(schemaVer, out reCrawlRequired));

                // 再度のクロールが必要ならメッセージを表示
                if (reCrawlRequired)
                {
                    MessageBox.Show(string.Format("Inazuma Searchのアップグレードにより、再度のクロール実行が必要となります。\nお手数をおかけしますが、起動後にクロールを実行してください。"), "確認");
                }

                // ユーザー設定を再読み込み (スキーマ更新で影響が及ぶ場合があるため)
                UserSettings.Load();
            }

            // 任意の索引更新は初回のみ確認し、見送った場合は設定画面から実行する
            if (!firstBoot && GM.GetSchemaVersion() == Groonga.Manager.RequiredSchemaVersion
                && !UserSettings.PlainData.SymbolIndexMigrationPrompted)
            {
                if (!RequestSymbolIndexMigration(null)) return false;
            }

            // DBがすでに存在しており、かつ前回の最終起動バージョンが0.21.0以前であれば、再クロールを促す
            if (!firstBoot && (UserSettings.LastBootVersion == null || UserSettings.LastBootVersion != null && UserSettings.LastBootVersion <= new SemVersion(0, 21, 0)))
            {
                if (Util.Confirm("【バージョンアップに伴うお知らせ】\nver 0.21.0以前のInazuma Searchをお使いいただいていた場合は、不具合により、Inazuma Searchが保持するクロール済み文書情報の一部が破損していた可能性があります。\nこれまでのバージョンで、クロール時や検索時にシステムエラーが多発していた方は、ご迷惑をおかけして申し訳ありませんが、クロール済み文書情報を一度削除していただいた上で、再度のクロール実行をお願いいたします。\n\nInazuma Searchが保持している、クロール済み文書情報を削除してもよろしいですか？\n（文書ファイルや設定情報は削除されません）"))
                {
                    var t = Task.Run(() =>
                    {
                        GM.Truncate(Table.Documents);
                        GM.Truncate(Table.DocumentsIndex);
                        DeleteAllThumbnailFiles();
                    });
                    var f = new ProgressForm(t, "クロール済み文書情報をクリアしています...");
                    f.ShowDialog();

                    Util.ShowInformationMessage("クロール済み文書情報を削除しました。\nお手数ですが、Inazuma Searchの起動後に、もう一度クロールを実行してください。");
                };
            }

            // サムネイルフォルダが存在しなければ作成
            Directory.CreateDirectory(ThumbnailDirPath);

            // 最終起動バージョンを保存
            UserSettings.SaveOnAfterBoot();

            // ログ出力
            Logger.Info("アプリケーションを起動しました");

            // 常駐クロールモードがONであれば、クロールを開始する
            if (UserSettings.AlwaysCrawlMode)
            {
                Crawler.StartAlwaysCrawl();
            }

            // 正常起動
            return true;
        }

        /// <summary>ユーザーの同意後に記号検索用DBへ更新する（UIスレッドで呼び出す）</summary>
        public virtual bool RequestSymbolIndexMigration(IWin32Window owner)
        {
            if (SymbolIndexMigrationIsRunning || GM.GetSchemaVersion() != Groonga.Manager.RequiredSchemaVersion) return true;
            if (Crawler.ManualCrawlIsRunning)
            {
                Util.ShowInformationMessage(owner, "クロールの終了後に、設定画面からデータベースを更新してください。");
                return true;
            }

            SymbolIndexMigrationIsRunning = true;
            var resumeAlwaysCrawl = Crawler.AlwaysCrawlIsRunning;
            var usable = true;
            try
            {
                // アプリのバージョンとは別に、今回の更新を案内したことを記録する
                UserSettings.PlainData.SymbolIndexMigrationPrompted = true;
                UserSettings.Save();
                if (!Util.Confirm(owner,
                    "検索データベースを更新しますか？\n\n"
                    + "文書が多いと時間がかかります。空き容量も必要です。\n"
                    + "更新中は検索・クロールを使えません。アプリを終了しないでください。\n\n"
                    + "再クロールは不要です。更新は後から設定画面でも行えます。", defaultNo: true)) return true;

                // 常駐クロールの停止から復旧まで、クロールの自動再起動を禁止する
                Crawler.DisableAlwaysCrawlAutoReboot(() =>
                {
                    try
                    {
                        RunDatabaseUpdate(owner, "検索データベースを更新しています。しばらくお待ちください...", () =>
                        {
                            Crawler.StopAlwaysCrawlIfRunningAsync().GetAwaiter().GetResult();
                            GM.MigrateSymbolIndex();
                        });
                        Util.ShowInformationMessage(owner, "検索データベースを更新しました。\n再クロールは不要です。");
                    }
                    catch (Exception ex)
                    {
                        Logger.Error(ex, "記号検索用データベースの更新に失敗しました。");
                        if (GM.RecoveryRequired)
                        {
                            usable = false;
                            Util.ShowErrorMessage(owner, "索引更新を中断しました。DBと設定を退避し、状態を確認してください。");
                            return;
                        }
                        try
                        {
                            RunDatabaseUpdate(owner, "データベースを復旧しています...", GM.RecoverSymbolIndexMigration);
                            Util.ShowErrorMessage(owner, GM.GetSchemaVersion() == Groonga.Manager.AppSchemaVersion
                                ? "データベースの更新は完了しましたが、後処理でエラーが発生しました。\n再クロールは不要です。"
                                : "データベースを更新できませんでした。従来の構成で動作します。\n空き容量などを確認し、設定画面から再試行してください。");
                        }
                        catch (Exception recoveryError)
                        {
                            usable = false;
                            Logger.Error(recoveryError, "索引の復旧に失敗しました。");
                            Util.ShowErrorMessage(owner, "データベースを復旧できませんでした。\n文書情報を保護するため、アプリケーションを終了します。\n次回起動時に復旧を再試行します。");
                        }
                    }
                    finally
                    {
                        if (usable && resumeAlwaysCrawl && UserSettings.AlwaysCrawlMode && !Crawler.AlwaysCrawlIsRunning)
                            Crawler.StartAlwaysCrawl();
                    }
                });
            }
            finally
            {
                SymbolIndexMigrationIsRunning = false;
                if (!usable) Quit();
            }
            return usable;
        }

        /// <summary>例外をUIスレッドへ戻し、中断不可の既存進捗ダイアログでDB処理を実行する</summary>
        private void RunDatabaseUpdate(IWin32Window owner, string message, Action action)
        {
            Exception error = null;
            var task = Task.Run(() =>
            {
                try { action(); }
                catch (Exception ex) { error = ex; }
            });
            using (var form = new ProgressForm(task, message) { PreventCloseWhileRunning = true, ControlBox = false })
            {
                form.ShowDialog(owner);
            }
            task.GetAwaiter().GetResult();
            if (error != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
        }

        /// <summary>
        /// 実際にファイルを検索する対象フォルダパスを決定する。
        /// 引数でリストが指定されていればそのパスリストを使用、指定されていなければユーザー設定から取得した全ての検索対象フォルダを返す。
        /// </summary>
        public virtual List<string> GetCrawlTargetDirPaths(IEnumerable<string> specifiedTargetDirPaths)
        {
            var usingTargetDirPaths = specifiedTargetDirPaths;
            if (usingTargetDirPaths == null)
            {
                usingTargetDirPaths = UserSettings.TargetFolders.Where(f => f.Type == UserSetting.TargetFolderType.DocumentFile)
                                                                .Select(f => f.Path).OrderBy(f => f).ToList();
            }

            return usingTargetDirPaths.ToList();
        }

        /// <summary>
        /// テキストファイルとして扱うファイル拡張子の一覧を取得。結果にドット記号は含まない (例: "txt")
        /// </summary>
        public virtual List<string> GetTextExtNames()
        {
            var textExtNames = UserSettings.TextExtensions.Select(x => x.ExtName).ToList();
            textExtNames.Add("txt");
            return textExtNames;
        }

        /// <summary>
        /// <see cref="ExtractFile(string, IEnumerable{string})" />で抽出した結果を表すクラスです。
        /// </summary>
        public abstract class ExtractFileResult
        {
        }

        /// <summary>
        /// <see cref="ExtractFile(string, IEnumerable{string})" />で抽出した結果（成功）を表すクラスです。
        /// </summary>
        public class ExtractFileSuccess : ExtractFileResult
        {
            public string Title { get; set; }
            public string Body { get; set; }
        }

        /// <summary>
        /// <see cref="ExtractFile(string, IEnumerable{string})" />で抽出した結果（失敗）を表すクラスです。
        /// </summary>
        public class ExtractFileFailed : ExtractFileResult
        {
            public string ErrorMessage { get; set; }
        }

        /// <summary>
        /// 拡張子に応じて、指定した文書ファイルの情報（件名、本文テキスト）を抽出
        /// </summary>
        /// <param name="path">文書ファイルパス</param>
        /// <returns>登録結果</returns>
        public virtual ExtractFileResult ExtractFile(
            string path
            , IEnumerable<string> textExtNames
        )
        {
            var ext = Path.GetExtension(path).TrimStart('.').ToLower();

            if (ext == "eml")
            {
                // メールの場合は、MIMEKitでパース
                using (var stream = File.OpenRead(path))
                {
                    // パーサを生成
                    var parser = new MimeParser(stream, MimeFormat.Entity);
                    while (!parser.IsEndOfStream)
                    {
                        var message = parser.ParseMessage();
                        return new ExtractFileSuccess() { Title = message.Subject, Body = message.TextBody ?? message.HtmlBody ?? "" };
                    }

                    // 1件もメールがなければ空文書とする
                    return new ExtractFileSuccess() { Body = "" };
                }
            }
            else if (textExtNames.Contains(ext))
            {
                // テキストの拡張子として登録されている場合は、テキストファイルとして読み込み
                Logger.Trace($"Extract as text file - {path}");
                using (var source = OpenTextSource(path))
                {
                    return ExtractText(source, UserSettings.TextFileMaxSizeByMB);
                }
            }
            else
            {
                // 上記以外の場合はXDoc2Txtを使用
                Logger.Trace($"Extract by xdoc2txt - {path}");
                var body = XDoc2TxtApi.Extract(path, UserSettings.DocumentExtractTimeoutSecond);
                return new ExtractFileSuccess() { Body = body };
            }
        }

        private static System.IO.Stream OpenTextSource(string path)
        {
            // 通常のファイルはストリームがハンドルを所有し、Dispose 時に確実に解放する。
            try { return System.IO.File.OpenRead(path); }
            catch (System.IO.PathTooLongException) { return File.OpenRead(path); }
        }

        internal static ExtractFileResult ExtractText(System.IO.Stream source, int maxSizeMB)
        {
            if (source.Length > maxSizeMB * 1024L * 1024)
            {
                return new ExtractFileFailed
                {
                    ErrorMessage = $"テキストファイルのサイズが、登録可能な最大サイズ（{maxSizeMB:#,0}MB）を超えています。　※最大サイズは詳細設定より変更可能です",
                };
            }
            string body;
            try { body = source.Length == 0 ? string.Empty : ReadText(source); }
            catch (DecoderFallbackException) { body = null; }
            if (body == null)
            {
                return new ExtractFileFailed
                {
                    ErrorMessage = "テキストファイルの読み込みに失敗しました。文字コードやファイルの内容を確認してください。",
                };
            }
            return new ExtractFileSuccess { Body = body.TrimEnd('\0') };
        }

        private static string ReadText(System.IO.Stream source)
        {
            const int bufferSize = 10 * 1024 * 1024;
            var buffer = new byte[(int)Math.Min(source.Length, bufferSize)];
            int count = 0;
            while (count < buffer.Length)
            {
                int n = source.Read(buffer, count, buffer.Length - count);
                if (n == 0) throw new System.IO.EndOfStreamException();
                count += n;
            }

            // UTF-32 LE と UTF-16 LE の共通の先頭 2 バイトだけでは判定しない。
            var bom = CharCode.GetPreamble(buffer, count);
            if (count == source.Length)
            {
                if (bom != null) return bom.GetString(buffer, count);

                string body;
                ReadJEnc.JP.GetEncoding(buffer, count, out body);
                if (body == null && count > 0 && buffer[count - 1] == 0)
                {
                    while (count > 0 && buffer[count - 1] == 0) count--;
                    if (count == 0) return string.Empty;
                    ReadJEnc.JP.GetEncoding(buffer, count, out body);
                }
                return body;
            }

            if (bom != null)
            {
                // StreamReader は末尾の未完の文字を捨てる場合がある。EOF で必ずデコーダーをフラッシュする。
                var encoding = bom.GetEncoding();
                var decoder = encoding.GetDecoder();
                source.Position = encoding.GetPreamble().Length;
                var chars = new char[encoding.GetMaxCharCount(65536)];
                var result = new StringBuilder();
                do
                {
                    count = source.Read(buffer, 0, 65536);
                    result.Append(chars, 0, decoder.GetChars(buffer, 0, count, chars, 0, count == 0));
                } while (count != 0);
                return result.ToString();
            }

            // ASCII だけの先頭部分や、最初の多バイト文字の途中で判定しない。
            // 日本語の判別材料が現れるまで同じバッファを使い、本文は先頭から読む。
            while (true)
            {
                var first = 0;
                while (first < count && buffer[first] > 0 && buffer[first] < 128 && buffer[first] != 0x1b) first++;
                if (count - first >= 4096 || source.Position == source.Length) break;
                count -= first;
                if (count > 0) Buffer.BlockCopy(buffer, first, buffer, 0, count);
                var n = source.Read(buffer, count, buffer.Length - count);
                if (n == 0) throw new System.IO.EndOfStreamException();
                count += n;
            }
            string sample;
            var guess = ReadJEnc.JP.GetEncoding(buffer, count, out sample);
            source.Position = 0;
            var textEncoding = guess == null ? new UTF8Encoding(false, true) : guess.GetEncoding();
            using (var reader = new System.IO.StreamReader(source, textEncoding, false, 4096, leaveOpen: true))
            {
                return reader.ReadToEnd();
            }
        }

        /// <summary>
        /// ユーザー設定から無視設定一覧を取得
        /// </summary>
        public virtual List<IgnoreSetting> GetIgnoreSettings()
        {
            var settings = new List<IgnoreSetting>();
            foreach (var folderSetting in UserSettings.TargetFolders)
            {
                if (folderSetting.IgnoreSettingLines != null && folderSetting.IgnoreSettingLines.Count >= 1)
                {
                    var newSetting = IgnoreSetting.Load(folderSetting.Path, folderSetting.IgnoreSettingLines);
                    settings.Add(newSetting);
                }
            }

            return settings;
        }

        /// <summary>
        /// 常駐クロールモードを切り替える
        /// </summary>
        /// <param name="ownerForm"></param>
        /// <param name="flag"></param>
        public virtual void ChangeAlwaysCrawlMode(IWin32Window ownerForm, bool flag)
        {
            UserSettings.SaveAlwaysCrawlMode(flag);

            // 常駐クロールの自動再起動を無効化
            Crawler.DisableAlwaysCrawlAutoReboot(() =>
            {
                // 常駐クロールを起動or停止
                if (flag)
                {
                    // 別の画面で既に有効になっている場合は二重に開始しない
                    Crawler.ResumeAlwaysCrawlIfEnabled();

                    // 通知アイコンを表示する
                    if (Core.Application.NotifyIcon != null)
                    {
                        Core.Application.NotifyIcon.Visible = true;
                    }
                }
                else
                {
                    RunDatabaseUpdate(ownerForm, "常駐クロールを停止しています...", () =>
                    {
                        // 監視を停止してからスタートアップ起動を解除する
                        Crawler.StopAlwaysCrawlIfRunningAsync().GetAwaiter().GetResult();
                        UserSettings.SaveStartUp(false);
                        if (File.Exists(StartupShortcutPath)) File.Delete(StartupShortcutPath);
                    });

                    // 通知アイコンを隠す
                    if (Core.Application.NotifyIcon != null)
                    {
                        Core.Application.NotifyIcon.Visible = false;
                    }

                }
            });
        }

        /// <summary>
        /// スタートアップ起動ON/OFFを切り替える
        /// </summary>
        /// <param name="ownerForm"></param>
        /// <param name="flag"></param>
        public virtual void ChangeStartUp(IWin32Window ownerForm, bool flag)
        {
            UserSettings.SaveStartUp(flag);

            // スタートアップフォルダに作成するショートカットのパス
            if (flag)
            {
                var mainTask = Task.Run(() =>
                {
                    // InazumaSearchへのショートカットを作成
                    // from https://dobon.net/vb/dotnet/file/createshortcut.html

                    // ショートカットのリンク先
                    var targetPath = Path.Combine(System.Windows.Forms.Application.StartupPath, "InazumaSearch.exe");

                    // WshShellを作成
                    var t = Type.GetTypeFromCLSID(new Guid("72C24DD5-D70A-438B-8A42-98424B88AFB8"));
                    dynamic shell = Activator.CreateInstance(t);

                    // WshShortcutを作成
                    var shortcut = shell.CreateShortcut(StartupShortcutPath);

                    // リンク先
                    shortcut.TargetPath = targetPath;
                    shortcut.Arguments = " --background";
                    // アイコンのパス
                    shortcut.IconLocation = targetPath + ",0";

                    // ショートカットを作成
                    shortcut.Save();

                    // 後始末
                    System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shortcut);
                    System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell);
                });

                var f = new ProgressForm(mainTask, "自動起動の設定を行っています...");
                f.ShowDialog(ownerForm);

            }
            else
            {
                var mainTask = Task.Run(() =>
                {
                    // ショートカットの削除
                    if (File.Exists(StartupShortcutPath)) File.Delete(StartupShortcutPath);
                });

                var f = new ProgressForm(mainTask, "自動起動の設定を解除しています...");
                f.ShowDialog(ownerForm);

            }
        }

        /// <summary>
        /// 進捗フォームを表示した状態で、指定処理を実行。
        /// 現在実行中の常駐クロール処理がある場合、その常駐クロールを停止したうえで指定処理を実行し、完了後に必要に応じて常駐クロールを再開する
        /// （DB全体に影響を与える更新操作などの実行時に使用）
        /// </summary>
        public virtual void InvokeWithProgressFormWithoutAlwaysCrawl(IWin32Window ownerForm, string caption, Action mainProc)
        {
            // 停止待ちから再開まで、監視タイマーによる自動再起動を抑止する
            Crawler.DisableAlwaysCrawlAutoReboot(() =>
            {
                // 閉じる操作で停止待ちを打ち切らず、処理が完了してからUIスレッドに戻る
                RunDatabaseUpdate(ownerForm, caption, () =>
                {
                    Crawler.StopAlwaysCrawlIfRunningAsync().GetAwaiter().GetResult();
                    mainProc?.Invoke();
                });

                Crawler.ResumeAlwaysCrawlIfEnabled();
            });
        }

        /// <summary>
        /// 常駐クロール実行中であれば再起動する
        /// </summary>
        public virtual void RestartAlwaysCrawlIfRunning(Form ownerForm)
        {
            if (!Crawler.AlwaysCrawlIsRunning) return;

            // ダイアログ表示中に重なった設定変更は、進行中の再起動でまとめて反映する
            ownerForm.Invoke((MethodInvoker)delegate
            {
                if (Crawler.AlwaysCrawlAutoRebootDisabled || !Crawler.AlwaysCrawlIsRunning) return;
                InvokeWithProgressFormWithoutAlwaysCrawl(ownerForm, "常駐クロールを再起動中...", null);
            });
        }

        /// <summary>
        /// 文書データのラベル情報を一括更新
        /// </summary>
        public virtual void UpdateDocumentFolderLabels()
        {
            PrepareDocumentFolderLabels().Invoke();
        }

        // 設定保存前に対象を確定し、保存成功後に新しいラベルを反映する。
        internal Action PrepareDocumentFolderLabels()
        {
            var selectRes = GM.Select(
                  Table.Documents
                , outputColumns: new[] { Column.Documents.KEY }
                , limit: -1
                , sortKeys: new[] { Column.Documents.KEY }
            );

            var result = selectRes.SearchResult;
            var documentKeys = new HashSet<string>();
            if (result.Records.Count != result.NHits) GM.RejectDocumentList();
            foreach (var record in result.Records)
            {
                var key = record.Key as string;
                if (string.IsNullOrEmpty(key) || !documentKeys.Add(key)) GM.RejectDocumentList();
            }
            return () => ApplyDocumentFolderLabels(documentKeys);
        }

        private void ApplyDocumentFolderLabels(IEnumerable<string> documentKeys)
        {
            var values = new List<IDictionary<string, object>>();
            foreach (var key in documentKeys)
            {
                var valueDict = new Dictionary<string, object>
                {
                    [Column.Documents.KEY] = key
                };

                var labels = UserSettings.FindTargetFoldersFromDocumentKey(key)
                                .Where((f2) => !string.IsNullOrEmpty(f2.Label))
                                .Select((f2) => f2.Label)
                                .ToList();

                valueDict[Column.Documents.FOLDER_LABELS] = labels;

                values.Add(valueDict);
            }

            if (values.Count > 0) GM.Load(table: Table.Documents, values: values);
        }


        /// <summary>
        /// 無視対象のファイル情報 (GetIgnoredDocumentRecordsで取得)
        /// </summary>
        public class IgnoredDocumentRecord
        {
            public string Key { get; set; }
            public string FilePath { get; set; }
        }

        /// <summary>
        /// 無視対象のファイル情報を、クロール済みの文書データの中から一括取得
        /// </summary>
        public virtual List<IgnoredDocumentRecord> GetIgnoredDocumentRecords(IgnoreSetting ignoreSetting)
        {
            var ret = new List<IgnoredDocumentRecord>();

            // 無視対象となりうる文書データを全取得
            var selectRes = GM.Select(
                  Table.Documents
                , outputColumns: new[] { Column.Documents.KEY, Column.Documents.FILE_PATH }
                , limit: -1
                , sortKeys: new[] { Column.Documents.KEY }
                , filter: $"{Column.Documents.KEY} @^ {Groonga.Util.EscapeForScriptStringValue(Util.MakeDocumentDirKeyPrefix(ignoreSetting.DirPathLower))}" // ベースフォルダパスから始まるキーを検索
            );

            // 無視対象の文書データをリストに格納して返す
            var ignoredPaths = new List<string>();
            foreach (var rec in selectRes.SearchResult.Records)
            {
                var key = (string)rec.Key;
                var path = (string)rec[Column.Documents.FILE_PATH];

                if (ignoreSetting.IsMatch(path, isDirectory: false))
                {
                    ret.Add(new IgnoredDocumentRecord { Key = key, FilePath = path });
                }
            };
            return ret;
        }

        /// <summary>
        /// 無視対象のファイルを一括削除
        /// </summary>
        public virtual void DeleteIgnoredDocumentRecords(IgnoreSetting ignoreSetting)
        {
            // 無視対象のファイル情報を取得
            var recs = GetIgnoredDocumentRecords(ignoreSetting);

            // ログ出力
            foreach (var rec in recs)
            {
                Logger.Debug($"Purge - {rec.FilePath}");
            }

            // 20件ずつまとめて削除
            var chunkSize = 20;
            var chunks = recs.Select((r, i) => Tuple.Create(r, i))
                             .GroupBy(t => t.Item2 / chunkSize)
                             .Select(g => g.Select(t => t.Item1));

            foreach (var recsInChunk in chunks)
            {
                var subExprs = recsInChunk.Select(r => $"{Column.Documents.KEY} == {Groonga.Util.EscapeForScriptStringValue(r.Key)}");
                GM.Delete(Table.Documents, filter: string.Join(" || ", subExprs));
            };
        }

        /// <summary>
        /// サムネイル画像をすべて削除
        /// </summary>
        public virtual void DeleteAllThumbnailFiles()
        {
            if (!Directory.Exists(ThumbnailDirPath)) return;
            foreach (var path in Directory.GetFiles(ThumbnailDirPath, "*.png"))
            {
                File.Delete(path);
            }
        }

        /// <summary>
        /// 文書DB保存先フォルダを変更
        /// </summary>
        /// <remarks>
        /// 変更処理に成功した場合はtrue、失敗した場合はfalse
        /// </remarks>
        public virtual bool ChangeDocumentDBDir(string newDirPath, out string errorMessage, IProgress<ProgressGuageState> progress = null)
        {
            // 出力変数初期化
            errorMessage = null;


            // 進捗を表すオブジェクトを作成
            var progressState = new ProgressGuageState() { Indeterminate = true };
            if (progress != null) progress.Report(progressState);

            if (GM.RecoveryRequired || File.Exists(Path.Combine(newDirPath, Groonga.Manager.ReviewFileName)) ||
                File.Exists(Path.Combine(newDirPath, Groonga.Manager.DB_NAME)))
            {
                errorMessage = "確認が必要なDBまたは既存のDBがあるため移動できません。DBの状態と移動先を確認してください。";
                return false;
            }

            // 書き込み可能なフォルダかどうかをチェック (テキストファイルを書き込む)
            try
            {
                var testFilePath = Path.Combine(newDirPath, Guid.NewGuid().ToString("N") + ".tmp");
                File.WriteAllText(testFilePath, "test");

                // 書き込みに成功した場合は、書き込んだファイルを削除
                File.Delete(testFilePath);
            }
            catch (Exception ex)
            {
                Logger.Error(ex);
                errorMessage = "移動先へのファイルの書き込みに失敗しました。";
                return false;
            }

            // Groongaを停止
            GM.Shutdown();

            // 移動対象のファイルリストを取得
            var fromFiles = GM.GetDBFiles();

            // 元フォルダ内の各ファイルについて、ファイルサイズ合計値を取得
            var fromFileSizeMap = fromFiles.ToDictionary(p => p, p => File.GetSize(p));
            var fromFileTotalSize = fromFileSizeMap.Values.Sum();

            // 進捗状態を設定
            progressState.Value = 0;
            progressState.Maximum = 1000;
            progressState.Indeterminate = false;
            if (progress != null) progress.Report(progressState);

            var copyWeight = 800;
            var deleteWeight = progressState.Maximum - copyWeight;

            // コピー処理
            var copiedSize = (long)0;
            var copiedDestPaths = new List<string>();
            try
            {
                // 移動先に別のDBファイルがあれば上書きせず中断する
                foreach (var fromPath in fromFiles)
                {
                    var toPath = Path.Combine(newDirPath, Path.GetFileName(fromPath));
                    File.Copy(fromPath, toPath, overwrite: false);

                    // コピーを実施したパスを記録
                    copiedDestPaths.Add(toPath);

                    // コピー済ファイルサイズを加算
                    copiedSize += fromFileSizeMap[fromPath];

                    // 進捗状態を設定
                    progressState.Value = (int)Math.Round(((decimal)copiedSize / (decimal)fromFileTotalSize) * copyWeight);
                    if (progress != null) progress.Report(progressState);
                }
            }
            catch (Exception ex)
            {
                Logger.Error(ex);

                // 途中で例外が発生した場合は、（可能であれば）コピー先のファイルを削除してから中断
                foreach (var destPath in copiedDestPaths)
                {
                    try
                    {
                        File.Delete(destPath);
                    }
                    catch (Exception ex2)
                    {
                        Logger.Error(ex2);
                    }
                }

                errorMessage = "移動先へのファイルの書き込みに失敗しました。";
                return false;
            }

            // コピーが終了したなら、元フォルダのファイルを削除
            var deletedSize = (long)0;
            foreach (var fromPath in fromFiles)
            {
                // 削除
                File.Delete(fromPath);

                // 削除済ファイルサイズを加算
                deletedSize += fromFileSizeMap[fromPath];

                // 進捗状態を設定
                progressState.Value = copyWeight + (int)Math.Round(((decimal)deletedSize / (decimal)fromFileTotalSize) * deleteWeight);
                if (progress != null) progress.Report(progressState);
            }

            // 新しい文書DBフォルダパスを記録
            this.UserSettings.SaveDocumentDBDirPath(newDirPath);

            // Groonga ManagerのDBパスを置き換える
            GM.DBDirPath = newDirPath;

            // Groongaを起動
            GM.Boot();

            return true;
        }

        /// <summary>
        /// 指定された処理を実行。例外が発生した場合は例外ダイアログを表示し、処理を終了する
        /// </summary>
        public virtual void ExecuteInExceptionCatcher(Action act)
        {
            // デバッガがアタッチされていれば、例外ダイアログは表示しない
            if (Debugger.IsAttached)
            {
                act.Invoke();
                return;
            }

            try
            {
                act.Invoke();
            }
            catch (Exception ex)
            {
                var f2 = new SystemErrorDialog(ex);
                f2.ShowDialog();
                Quit();
            }
        }

        /// <summary>
        /// 指定された処理を実行。例外が発生した場合は例外ダイアログを表示し、処理を終了する
        /// </summary>
        public virtual T ExecuteInExceptionCatcher<T>(Func<T> act)
        {
            // デバッガがアタッチされていれば、例外ダイアログは表示しない
            if (Debugger.IsAttached)
            {
                return act.Invoke();
            }

            try
            {
                return act.Invoke();
            }
            catch (Exception ex)
            {
                var f2 = new SystemErrorDialog(ex);
                f2.ShowDialog();
                Quit();
                return default(T);
            }
        }

        /// <summary>
        /// コマンドライン引数を解析する
        /// </summary>
        /// <param name="args"></param>
        /// <returns></returns>
        public static CommandLineOptions ParseCommandLineOptions(string[] args, out string errorMessage)
        {
            // コマンドライン引数の解析
            CommandLineOptions res = null;
            string innerErrorMessage = null;

            CommandLine.Parser.Default.ParseArguments<CommandLineOptions>(args).WithParsed((opts) =>
            {
                res = opts;

                if (!Directory.Exists(opts.HtmlFullPath) || !File.Exists(Path.Combine(opts.HtmlFullPath, "index.html")))
                {
                    innerErrorMessage = $"有効なhtmlフォルダが存在しません。(探索パス: {opts.HtmlFullPath})";
                }

            }).WithNotParsed((errors) =>
            {
                innerErrorMessage = errors.First().ToString();
            });

            // 結果の返却
            errorMessage = innerErrorMessage;
            return res;
        }

        /// <summary>
        /// ファイルサイズを取得。失敗した場合はnullを返す
        /// </summary>
        /// <param name="path">ファイルパス</param>
        /// <returns>成功...ファイルサイズ / 失敗...null</returns>
        public long? TryGetFileSize(string path)
        {
            try
            {
                return File.GetSize(path);
            }
            catch (Exception ex)
            {
                Logger.Warn(ex);
                return null;
            }
        }

        /// <summary>
        /// アプリケーションを終了
        /// </summary>
        public static void Quit()
        {
            // 通知アイコンが存在していれば解放
            if (NotifyIcon != null)
            {
                NotifyIcon.Dispose();
            }

            System.Windows.Forms.Application.Exit();

        }

        /// <summary>
        /// アプリケーション全体を再起動
        /// </summary>
        /// <remarks>from https://dobon.net/vb/dotnet/programing/applicationrestart.html</remarks>
        public static void Restart(bool forceDebug = false)
        {
            //拡張:デバッガがアタッチされている場合は再起動不可 (メインアプリを終了した時点でデバッグも終了するため)
            if (Debugger.IsAttached)
            {
                return;
            }

            //プロセスのIDを取得する
            var processId = System.Diagnostics.Process.GetCurrentProcess().Id;
            //アプリケーションが終了するまで待機する時間
            var waitTime = 30000;
            //コマンドライン引数を作成する
            var cmd = "\"" + processId.ToString() + "\" " +
                "\"" + waitTime.ToString() + "\" " +
                (forceDebug ? Environment.CommandLine.Replace("InazumaSearch.exe", "InazumaSearch_Debug.exe") : Environment.CommandLine);
            //再起動用アプリケーションのパスを取得する
            var restartPath = Path.Combine(
                System.Windows.Forms.Application.StartupPath, "restart.exe");
            //再起動用アプリケーションを起動する
            System.Diagnostics.Process.Start(restartPath, cmd);
            //アプリケーションを終了する
            Quit();
        }
    }
}
