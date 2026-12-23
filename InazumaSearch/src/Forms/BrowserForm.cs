using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using Alphaleonis.Win32.Filesystem;
using CefSharp;
using CefSharp.WinForms;
using InazumaSearch.Core;
using InazumaSearch.Core.Crawl;
using InazumaSearch.Groonga.Exceptions;
using Microsoft.WindowsAPICodePack.Dialogs;
using Newtonsoft.Json;

namespace InazumaSearch.Forms
{
    public partial class BrowserForm : Form
    {
        private bool manualCrawlStarting;
        private CrawlProgressForm activeCrawlProgressForm;

        public ChromiumWebBrowser ChromeBrowser { get; set; }
        public Core.Application App { get; set; }
        public DBStateApi DBState { get; set; }
        public CefApi Api { get; set; }
        public CefAsyncApi AsyncApi { get; set; }

        protected int AlwaysCrawlProgressTick { get; set; } = 0;
        protected const int AlwaysCrawlProgressTickEnd = 30;
        protected DateTime? LastUpdatedCountDataInSettingPage { get; set; } = null;

        private static long CountFolder(Core.Application app, string path)
        {
            return app.GM.Select(Table.Documents, limit: 0, outputColumns: new[] { Groonga.VColumn.ID },
                filter: Util.DocumentFilter(path, true),
                retryReadOnly: true).SearchResult.NHits;
        }

        public class DBStateApi
        {
            public long? DocumentCount { get; set; }
            public string CountError { get; set; }
            public long TargetFolderCount { get; set; }
            public bool AlwaysCrawlMode { get; set; }
        }

        /// <summary>
        /// JavaScript内からアクセス可能なAPIオブジェクト
        /// </summary>
        public class CefApi
        {
            public BrowserForm OwnerForm { get; set; }
            public Core.Application App { get; set; }

            public CefApi()
            {
            }

            public bool IsDebugMode()
            {
                return App.DebugMode;
            }

            public bool IsPortableMode()
            {
                return ApplicationEnvironment.IsPortableMode();
            }

            public bool IsUpdateCheckFailed()
            {
                return !ISAutoUpdater.UpdateCheckFinished;
            }

            public string GetUserSettings()
            {
                return JsonConvert.SerializeObject(App.UserSettings.PlainData);
            }

            /// <summary>設定画面に表示する検索DBの更新状態を取得する</summary>
            public bool IsSymbolIndexMigrationRequired()
            {
                try { return App.GM.GetSchemaVersion() == Groonga.Manager.RequiredSchemaVersion; }
                catch (GroongaFailure ex) when (ex.IsExpected) { return false; }
            }

            public string GetVersionCaption()
            {
                return ApplicationEnvironment.GetVersionCaption();
            }

            /// <summary>
            /// 最終クロール日時を表す文字列を取得
            /// </summary>
            /// <returns></returns>
            public string GetLastCrawlTimeCaption()
            {
                if (App.UserSettings.AlwaysCrawlMode)
                {
                    return App.GM.RecoveryRequired ? "常駐クロール停止中（DBの確認が必要です）" : "常駐クロール実行中";

                }
                else
                {
                    var lastCrawlTime = App.UserSettings.LastCrawlTime;
                    if (lastCrawlTime != null)
                    {
                        return "最終実行: " + lastCrawlTime.Value.ToString("yyyy/MM/dd HH:mm");
                    }
                }

                return "";
            }

            public void ShowErrorMessage(string message)
            {
                OwnerForm.InvokeOnUIThread((f) => Util.ShowErrorMessage(f,
                    message
                ));
            }


            public void OpenFile(string path)
            {
                OwnerForm.InvokeOnUIThread((f) => f.OpenFileByResultSelect(path));
            }


            public void OpenFolder(string path)
            {
                OwnerForm.InvokeOnUIThread((f) => f.OpenFolder(path));
            }

            /// <summary>
            /// 外部リンクを標準ブラウザで開く
            /// </summary>
            /// <param name="url"></param>
            public void OpenExternalLink(string url)
            {
                Process.Start(url);
            }

            public void OpenDipswForm()
            {
                OwnerForm.InvokeOnUIThread((owner) =>
                {
                    var f = new DipswForm(App);
                    f.ShowDialog(owner);
                });

            }

            /// <summary>
            /// 検索フォルダ選択ダイアログを開く
            /// </summary>
            /// <param name="inputFolderPath">入力されているフォルダパス</param>
            public void OpenSearchFolderSelectForm(string inputFolderPath)
            {
                OwnerForm.InvokeOnUIThread((owner) =>
                {
                    var dialog = new SearchFolderSelectDialog(App, inputFolderPath);
                    var res = dialog.ShowDialog(owner);

                    if (res == DialogResult.OK && !string.IsNullOrWhiteSpace(dialog.SelectedFolderPath))
                    {
                        owner.SetSelectedFolderPath(dialog.SelectedFolderPath);
                    }
                });
            }

            /// <summary>
            /// 検索フォルダ絞り込みダイアログを開く
            /// </summary>
            /// <param name="queryObject">最後の検索パラメータ</param>
            public void OpenSearchFolderDrilldownForm(
                IDictionary<string, object> queryObject
                , string selectedFormat = null
                , string selectedFolderLabel = null
            )
            {
                if (!SearchEngine.Condition.IsValidQuery(queryObject))
                {
                    ShowErrorMessage("検索条件を入力してから絞り込んでください。");
                    return;
                }
                var cond = new Core.SearchEngine.Condition(queryObject, selectedFormat, selectedFolderLabel);
                OwnerForm.InvokeOnUIThread((owner) =>
                {
                    var dialog = new SearchFolderSelectDialog(App, cond);
                    var res = dialog.ShowDialog(owner);

                    if (res == DialogResult.OK && !string.IsNullOrWhiteSpace(dialog.SelectedFolderPath))
                    {
                        owner.FolderDrilldown(dialog.SelectedFolderPath);
                    }
                });
            }

            public void CrawlStart(string targetFoldersJSON = null)
            {
                if (App.SymbolIndexMigrationIsRunning) return;
                string[] targetFolders = null;
                if (targetFoldersJSON != null)
                {
                    targetFolders = JsonConvert.DeserializeObject<string[]>(targetFoldersJSON);
                }
                OwnerForm.InvokeOnUIThread(f =>
                {
                    var paths = targetFolders == null ? null : App.UserSettings.ResolveCrawlSelection(targetFolders);
                    if (paths == null && (targetFolders != null || App.UserSettings.TargetFolders.Count != 1))
                    {
                        Util.ShowErrorMessage(f, "検索対象フォルダが変更されました。もう一度クロール対象を選択してください。");
                        return;
                    }
                    f.CrawlStart(paths);
                });
            }

            public string SelectDirectory()
            {
                string path = null;
                OwnerForm.InvokeOnUIThread((f) =>
                {
                    path = f.SelectDirectory();
                });
                return path;
            }

            /// <summary>
            /// 検索対象フォルダを追加する
            /// </summary>
            /// <returns>現在の文書数</returns>
            public string AddTargetDirectory(string path)
            {
                return App.ExecuteInExceptionCatcher(() =>
                {
                    if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
                    {
                        ShowErrorMessage("アクセスできるフォルダを指定してください。");
                        return null;
                    }
                    var folder = new UserSetting.TargetFolder { Path = path, Type = UserSetting.TargetFolderType.DocumentFile };
                    if (!App.UserSettings.TryAddFolder(folder))
                    {
                        ShowErrorMessage("フォルダが未指定か、すでに登録済みです。");
                        return null;
                    }

                    // 常駐クロール実行中であれば再起動
                    App.RestartAlwaysCrawlIfRunning(OwnerForm);

                    long? fileCount = null;
                    try { fileCount = CountFolder(App, path); }
                    catch (GroongaFailure ex) when (ex.IsExpected)
                    {
                        ShowErrorMessage("フォルダは追加しましたが、文書数を取得できません。" + ex.Guidance);
                    }
                    return JsonConvert.SerializeObject(new { fileCount, folder.Revision, pathHash = Util.HexDigest(App.HashProvider, path) });
                });

            }

            /// <summary>
            /// 検索対象フォルダを削除する
            /// </summary>
            public bool DeleteTargetDirectory(string path, string revision)
            {
                var deleted = false;
                OwnerForm.InvokeOnUIThread(owner =>
                {
                    if (App.Crawler.ManualCrawlIsRunning || Core.Application.BootingBrowserForms.Any(
                        form => ReferenceEquals(form.App, App) && form.manualCrawlStarting))
                    {
                        Util.ShowErrorMessage(owner, "手動クロールが完了してからフォルダを削除してください。");
                        return;
                    }
                    deleted = App.UserSettings.TryDeleteFolder(path, revision);
                    if (deleted) App.RestartAlwaysCrawlIfRunning(owner);
                });
                return deleted;
            }

            public void ShowIgnoreEditFormFromSearchResult(string path)
            {
                // 無視設定フォームを開く
                OwnerForm.InvokeOnUIThread((form) =>
                {
                    // 登録された対象フォルダのリストを取得し、パスが長い順に並べておく
                    var folders = App.UserSettings.TargetFolders.OrderByDescending(item => item.Path.Length);

                    // クリックしたファイルについて、どの対象フォルダに存在するかを特定（最もパスが長い＝階層が深いものを優先）
                    var folder = folders.FirstOrDefault(item => path.StartsWith(
                        item.Path.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));
                    if (folder == null)
                    {
                        Util.ShowErrorMessage(form, "対象フォルダが登録されていません。設定を確認してください。");
                        return;
                    }
                    var baseDirPath = folder.Path;
                    var relPath = path.Substring(baseDirPath.TrimEnd('\\').Length + 1);
                    var defaultPattern = (relPath.Contains(@"\") ? relPath : $@"\{relPath}");
                    using (var dialog = new IgnoreEditForm(IgnoreEditForm.EditMode.APPEND, baseDirPath, defaultPattern, App, folder.Revision))
                        dialog.ShowDialog(form);
                });

            }

            public void ShowIgnoreEditFormFromSetting(string dirPath, string revision)
            {
                // 無視設定フォームを開く
                OwnerForm.InvokeOnUIThread((form) =>
                {
                    // 無視設定ダイアログを開く
                    using (var dialog = new IgnoreEditForm(IgnoreEditForm.EditMode.UPDATE, dirPath, "", App, revision))
                        dialog.ShowDialog(form);
                });
            }

            public void ShowUpdateForm()
            {
                // 無視設定フォームを開く
                OwnerForm.InvokeOnUIThread((form) =>
                {
                    ISAutoUpdater.ShowUpdateForm();
                });

            }

            public string UpdateFolderLabel(string path, string label, string revision)
            {
                if (App.UserSettings.FindFolder(path, revision) == null) return null;
                string result = null;
                OwnerForm.InvokeOnUIThread(f =>
                {
                    if (App.Crawler.ManualCrawlIsRunning || App.SymbolIndexMigrationIsRunning ||
                        Core.Application.BootingBrowserForms.Any(form => ReferenceEquals(form.App, App) && form.manualCrawlStarting))
                    {
                        Util.ShowErrorMessage(f, "クロールや索引の更新が完了してからラベルを変更してください。");
                        return;
                    }
                    string error = null;
                    App.InvokeWithProgressFormWithoutAlwaysCrawl(f, "DBのラベル情報を更新中...", () =>
                    {
                        try
                        {
                            App.GM.EnsureAvailable();
                            result = App.UserSettings.ChangeLabel(path, revision, label, App.PrepareDocumentFolderLabels);
                        }
                        catch (GroongaFailure ex) when (ex.IsExpected)
                        {
                            error = "文書へのラベル反映を確認できません。設定と検索結果を確認してください。" + ex.Guidance;
                        }
                    });
                    if (error != null) Util.ShowErrorMessage(f, error);
                });
                return result;
            }
        }

        /// <summary>
        /// JavaScript内からアクセス可能な非同期処理用APIオブジェクト
        /// </summary>
        public class CefAsyncApi
        {

            public ChromiumWebBrowser Browser { get; set; }
            public BrowserForm OwnerForm { get; set; }
            public Core.Application App { get; set; }

            public IList<Tuple<DateTime, string>> UserInputLogs { get; protected set; }

            internal CefAsyncApi() : this(null) { }

            public CefAsyncApi(ChromiumWebBrowser browser)
            {
                Browser = browser;
                UserInputLogs = new List<Tuple<DateTime, string>>();
            }

            /// <summary>Chromiumをブロックせず、UIスレッドでDB更新を確認・実行する</summary>
            public void MigrateSymbolIndex()
            {
                OwnerForm.InvokeOnUIThread(owner =>
                {
                    if (!App.Crawler.CanStartCrawl)
                    {
                        Util.ShowErrorMessage(owner, "検索DBの状態を確認するまで索引は更新できません。");
                        return;
                    }
                    if (App.RequestSymbolIndexMigration(owner))
                        owner.TryEvaluateJavaScriptAsync("refreshSymbolIndexMigration();");
                });
            }

            public string SearchTargetDirectories(string order = null)
            {
                return App.ExecuteInExceptionCatcher<string>(() =>
                {
                    var targetDirectories = new List<UserSetting.TargetFolder>();
                    var pathHashes = new Dictionary<string, string>();
                    var fileCounts = new Dictionary<string, long?>();
                    string errorMessage = null;
                    var ignoreSettingCounts = new Dictionary<string, long>();
                    var excludingFlags = new Dictionary<string, bool>();

                    // フォルダ設定ごとにループ
                    // 処理順は引数により変える
                    IEnumerable<UserSetting.TargetFolder> folders;
                    if (order == "crawlFolderSelect" && App.UserSettings.LastExcludingDirPaths != null)
                    {
                        // クロール時のフォルダ選択で、前回クロール時のフォルダ情報が存在する場合は、
                        // 前回クロール時に除外しているフォルダを後ろに回す
                        folders = App.UserSettings.TargetFolders.OrderBy(f => Tuple.Create((App.UserSettings.LastExcludingDirPaths.Contains(f.Path) ? 1 : 0), f.Path));
                    }
                    else
                    {
                        folders = App.UserSettings.TargetFolders.OrderBy(f => f.Path);
                    }

                    foreach (var folder in folders)
                    {
                        targetDirectories.Add(folder);

                        // 件数取得が失敗してもフォルダ設定は表示する。同じ障害をフォルダ数だけ繰り返さない。
                        long? count = null;
                        if (errorMessage == null)
                        {
                            try { count = CountFolder(App, folder.Path); }
                            catch (GroongaFailure ex) when (ex.IsExpected)
                            {
                                errorMessage = "フォルダの文書数を取得できません。" + ex.Guidance;
                            }
                        }
                        pathHashes[folder.Path] = Util.HexDigest(App.HashProvider, folder.Path);
                        fileCounts[folder.Path] = count;
                        ignoreSettingCounts[folder.Path] = folder.IgnoreSettingLines.Count;
                        excludingFlags[folder.Path] = (App.UserSettings.LastExcludingDirPaths != null && App.UserSettings.LastExcludingDirPaths.Contains(folder.Path));
                    }

                    return JsonConvert.SerializeObject(new { targetDirectories, revisions = targetDirectories.Select(d => d.Revision), pathHashes, fileCounts, ignoreSettingCounts, excludingFlags, errorMessage });
                });
            }

            public string GetHighlightedBody(string key, string queryKeyword, string queryBody)
            {
                return App.ExecuteInExceptionCatcher<string>(() =>
                {
                    var groongaQueries = new List<string>();
                    var groongaFilters = new List<string>();

                    if (!string.IsNullOrWhiteSpace(queryKeyword))
                    {
                        // Groongaのクエリ構文は一部のみ有効
                        // バックスラッシュ、シングルクォート、コロンなどの特殊記号はエスケープする
                        // 有効なのは " - ( ) のみ
                        groongaQueries.Add(queryKeyword
                                            .Replace(@"\", @"\\")
                                            .Replace("'", @"\'")
                                            .Replace(":", @"\:")
                                            .Replace("+", @"\+"));
                    }
                    if (!string.IsNullOrWhiteSpace(queryBody))
                    {
                        groongaQueries.Add(string.Format("{0}:@{1}"
                                                       , Column.Documents.BODY
                                                       , Groonga.Util.EscapeForQueryValue(queryBody)));
                    }
                    groongaFilters.Add(string.Format("{0} == {1}", Column.Documents.KEY, Groonga.Util.EscapeForScriptStringValue(key)));

                    // SELECT実行
                    var joinedQuery = string.Join(" ", groongaQueries.Select(q => "(" + q + ")"));
                    var joinedFilter = string.Join(" && ", groongaFilters.Select(q => "(" + q + ")"));

                    var expr = "highlight_html(body)";
                    Groonga.SelectResult selectRes;
                    try
                    {
                        selectRes = App.GM.Select(Table.Documents, query: joinedQuery, filter: joinedFilter,
                            matchColumns: new[] { "body" }, outputColumns: new[] { expr, Groonga.VColumn.SCORE },
                            limit: 1, retryReadOnly: true);
                    }
                    catch (GroongaFailure ex) when (ex.IsExpected)
                    {
                        return JsonConvert.SerializeObject(new { errorMessage = "本文を表示できません。" + ex.Guidance });
                    }
                    var searchResult = selectRes.SearchResult;
                    if (searchResult.NHits >= 1)
                    {
                        // ハイライトHTMLを取得
                        var html = searchResult.Records[0].GetTextValue(expr);

                        // 行単位で分割し、「ハイライトを含む行数」の前後N行を取得
                        var lines = html.Split(new[] { "\r\n" }, StringSplitOptions.None).ToList();
                        var segments = new List<Tuple<int, int>>();
                        int? firstMatchInSegment = null;
                        int? lastMatchInSegment = null;
                        var segmentRange = 3;

                        for (var i = 0; i < lines.Count; i++)
                        {
                            var line = lines[i];
                            if (line.Contains("<span class=\"keyword\">"))
                            {
                                firstMatchInSegment = firstMatchInSegment ?? i; // セグメントがまだ開始していなければ開始
                                lastMatchInSegment = i;
                            }

                            // 最後にハイライトが含まれていた行から、規定行数以上離れていれば、セグメント確定
                            if (lastMatchInSegment != null && i > lastMatchInSegment + segmentRange)
                            {
                                var start = firstMatchInSegment.Value - segmentRange;
                                if (start < 0) start = 0;
                                var end = lastMatchInSegment.Value + segmentRange;
                                segments.Add(Tuple.Create(start, end));

                                // マッチ情報初期化
                                lastMatchInSegment = null;
                                firstMatchInSegment = null;
                            }
                        }

                        // ループ終了時に終了していない情報があれば、同様にセグメント確定
                        if (lastMatchInSegment != null)
                        {
                            var start = firstMatchInSegment.Value - segmentRange;
                            if (start < 0) start = 0;
                            var end = lines.Count - 1;
                            segments.Add(Tuple.Create(start, end));
                        }

                        // ハイライトHTMLの抜粋を生成
                        var outLines = new List<string>();
                        foreach (var segment in segments)
                        {
                            outLines.Add("<div style=\"border: 1px solid silver; margin: 0; padding: 1em; font-size: small; overflow-y: auto;\">");
                            outLines.AddRange(lines.GetRange(segment.Item1, segment.Item2 - segment.Item1 + 1));
                            outLines.Add("</div>");
                        }

                        // ハイライトされたHTML
                        var res = new { body = string.Join("\r\n", outLines), hitCount = searchResult.Records[0].GetIntValue(Groonga.VColumn.SCORE) };
                        return JsonConvert.SerializeObject(res);
                    }
                    else
                    {
                        return JsonConvert.SerializeObject(null);
                    }
                });
            }

            public void GetFileBody(string filePath)
            {
                OwnerForm.InvokeOnUIThread((f) =>
                {
                    App.ExecuteInExceptionCatcher(() =>
                    {
                        // ファイル本文の抽出
                        var textExtNames = App.GetTextExtNames();
                        var extRes = App.ExtractFile(filePath, textExtNames);

                        if (extRes is Core.Application.ExtractFileSuccess)
                        {
                            var dialog = new FileBodyViewDialog
                            {
                                Body = ((Core.Application.ExtractFileSuccess)extRes).Body
                            };
                            dialog.ShowDialog(f);
                        }
                        else
                        {
                            Util.ShowErrorMessage(((Core.Application.ExtractFileFailed)extRes).ErrorMessage);
                        }

                    });
                });

            }

            /// <summary>
            /// 学習のために入力ログを保持
            /// </summary>
            public void AddUserInputLog(DateTime timestamp, string text)
            {
                UserInputLogs.Add(Tuple.Create(timestamp, text));
            }

            /// <summary>
            /// 入力ログをクリア (ページ切り替え時などに使用)
            /// </summary>
            public void ClearUserInputLog()
            {
                UserInputLogs.Clear();
            }

            internal virtual void ReportFailure(string message)
            {
                OwnerForm.InvokeOnUIThread(f => Util.ShowErrorMessage(f, message));
            }

            /// <summary>
            /// 全文検索の実行
            /// </summary>
            /// <param name="query"></param>
            /// <param name="offset"></param>
            /// <returns></returns>
            public string Search(
                IDictionary<string, object> queryObject
                , bool learning = false
                , int offset = 0
                , string selectedFormat = null
                , string selectedFolderLabel = null
                , string selectedOrder = null
                , string selectedView = null
                , bool ignoreError = false
            )
            {
                return App.ExecuteInExceptionCatcher<string>(() =>
                {

                    if (App.SymbolIndexMigrationIsRunning)
                    {
                        if (!ignoreError) ReportFailure("検索DBの更新が完了してから再度検索してください。");
                        return null;
                    }

                    if (!SearchEngine.Condition.IsValidQuery(queryObject))
                    {
                        if (!ignoreError) ReportFailure("検索キーワード、ファイル名、本文のいずれかを入力してください。");
                        return null;
                    }

                    // 再試行は読み取り専用のSelect内で行う。学習は一度だけ送る。
                    if (learning && queryObject["keyword"] != null && !App.GM.RecoveryRequired)
                    {
                        try
                        {
                            var learnData = new List<Dictionary<string, object>>();
                            foreach (var log in UserInputLogs)
                            {
                                var data = new Dictionary<string, object>
                                {
                                    ["sequence"] = "1",
                                    ["time"] = Groonga.Util.ToUnixTime(log.Item1),
                                    ["item"] = log.Item2
                                };
                                learnData.Add(data);
                            }
                            var submitData = new Dictionary<string, object>
                            {
                                ["sequence"] = "1",
                                ["time"] = Groonga.Util.ToUnixTime(DateTime.Now),
                                ["item"] = (string)queryObject["keyword"],
                                ["type"] = "submit"
                            };
                            learnData.Add(submitData);
                            App.GM.Load(table: "event_query", each: "suggest_preparer(_id, type, item, sequence, time, pair_query)", values: learnData);
                            UserInputLogs.Clear();
                        }
                        catch (GroongaFailure ex) when (ex.IsExpected)
                        {
                            UserInputLogs.Clear();
                            if (!ignoreError) ReportFailure("学習処理に失敗したため、検索を中断しました。" + ex.Guidance);
                            return null;
                        }
                    }

                    // 処理時間の計測を開始
                    var sw = Stopwatch.StartNew();

                    // 全文検索の実行
                    var cond = new Core.SearchEngine.Condition(queryObject, selectedFormat, selectedFolderLabel);

                    var searchEngine = new SearchEngine(App);
                    var ret = searchEngine.Search(
                          cond
                        , offset
                        , selectedOrder
                        , selectedView
                    );

                    // 失敗した場合はエラーダイアログを表示して終了
                    if (!ret.success)
                    {
                        if (!ignoreError) ReportFailure(ret.errorMessage);
                        return null;
                    }

                    // 処理時間を結果オブジェクトにセット
                    ret.processTime = sw.Elapsed.TotalSeconds;

                    // 結果の返却
                    return JsonConvert.SerializeObject(ret);
                });

            }

            public string GetAutoCompleteData(string val)
            {
                return App.ExecuteInExceptionCatcher<string>(() =>
                {

                    var res = new Dictionary<string, object>();
                    if (string.IsNullOrWhiteSpace(val))
                    {
                        return JsonConvert.SerializeObject(res);
                    }

                    Groonga.RecordSet recordSet;
                    try { recordSet = App.GM.Suggest(types: new[] { "complete", "correct", "suggest" }, table: "item_query", column: "kana", query: val, frequencyThreshold: 1); }
                    catch (GroongaFailure ex) when (ex.IsExpected) { return JsonConvert.SerializeObject(res); }
                    foreach (var rec in recordSet.Records)
                    {
                        res[(string)rec.Key] = null;
                    }

                    return JsonConvert.SerializeObject(res);

                });
            }

            /// <summary>
            /// 常駐クロール設定の変更
            /// </summary>
            /// <param name="checked"></param>
            public void ChangeAlwaysCrawlMode(bool @checked)
            {
                if (App.SymbolIndexMigrationIsRunning) return;
                OwnerForm.InvokeOnUIThread((f) =>
                {
                    App.ChangeAlwaysCrawlMode(f, @checked);
                    if (@checked && !App.Crawler.CanStartCrawl)
                        Util.ShowErrorMessage(f, "常駐クロールの設定を保存しました。検索DBの状態を確認するまで開始できません。");
                    else if (@checked)
                    {
                        Util.ShowInformationMessage(f, "常駐クロールを開始しました。\nウインドウを閉じた後も、クロール処理を継続します。\n\nInazuma Searchを完全に終了したい場合は\nタスクバー内通知エリアのアイコンを右クリックして\n「終了」を選択してください。");
                    }
                });

            }

            /// <summary>
            /// 「Windowsログイン時に自動で起動」設定の変更
            /// </summary>
            /// <param name="checked"></param>
            public void ChangeStartUp(bool @checked)
            {
                OwnerForm.InvokeOnUIThread((f) =>
                {
                    App.ChangeStartUp(f, @checked);
                });
            }

            /// <summary>
            /// 検索処理時間表示ON/OFFの変更
            /// </summary>
            /// <param name="checked">変更後の値</param>
            public void ChangeDisplaySearchProcessTime(bool @checked)
            {
                App.UserSettings.SaveDisplaySearchProcessTime(@checked);
            }


        }

        public void InitializeChromium(string htmlDirPath)
        {
            if (!Cef.IsInitialized)
            {
                var settings = new CefSettings
                {
                    Locale = "ja-JP",
                    // テーマなどのブラウザ設定をユーザーデータ領域へ保存する
                    CachePath = Path.GetFullPath(Path.Combine(
                        Core.ApplicationEnvironment.DataDirPath ?? Core.ApplicationEnvironment.UserSettingDirPath,
                        "BrowserCache"))
                };

                // 画面自動テストからChromiumへ接続できるようにする
                if (App.RemoteDebuggingPort > 0)
                {
                    settings.RemoteDebuggingPort = App.RemoteDebuggingPort;
                }

                // レンダリングを最適化
                // from <https://teratail.com/questions/136022>
                settings.SetOffScreenRenderingBestPerformanceArgs();

                // Initialize cef with the provided settings
                Cef.Initialize(settings);
            }

            var indexPath = Path.Combine(htmlDirPath, "index.html");

            DBState = new DBStateApi();
            PrepareInitialDBState();

            // Create a browser component after all objects exposed to JavaScript are ready.
            ChromeBrowser = new ChromiumWebBrowser("about:blank");
            ChromeBrowser.BrowserSettings.AcceptLanguageList = "ja-JP";
            BrowserPanel.Controls.Add(ChromeBrowser);

            Api = new CefApi();
            ChromeBrowser.JavascriptObjectRepository.Register("api", Api, isAsync: false);
            AsyncApi = new CefAsyncApi(ChromeBrowser);
            ChromeBrowser.JavascriptObjectRepository.Register("asyncApi", AsyncApi, isAsync: true);
            ChromeBrowser.JavascriptObjectRepository.Register("dbState", DBState, isAsync: false);

            Api.App = App;
            Api.OwnerForm = this;
            AsyncApi.App = App;
            AsyncApi.OwnerForm = this;

            ChromeBrowser.IsBrowserInitializedChanged += ChromeBrowser_IsBrowserInitializedChanged;
            ChromeBrowser.FrameLoadStart += ChromeBrowser_FrameLoadStart;
            ChromeBrowser.FrameLoadEnd += ChromeBrowser_FrameLoadEnd;

            ChromeBrowser.Load(indexPath);
        }

        private void PrepareInitialDBState()
        {
            DBState.CountError = null;
            try
            {
                DBState.DocumentCount = App.GM.Select(Table.Documents, limit: 0,
                    outputColumns: new[] { Groonga.VColumn.ID }, retryReadOnly: true).SearchResult.NHits;
            }
            catch (GroongaFailure ex) when (ex.IsExpected)
            {
                DBState.DocumentCount = null;
                DBState.CountError = "登録文書数を取得できません。" + ex.Guidance;
            }
            DBState.TargetFolderCount = App.UserSettings.TargetFolders.Count;
            DBState.AlwaysCrawlMode = App.UserSettings.AlwaysCrawlMode;
        }

        private void ChromeBrowser_FrameLoadStart(object sender, FrameLoadStartEventArgs e)
        {
            if (e.Frame.IsMain && e.Url.EndsWith("index.html"))
            {
                // 設定画面で変更された検索対象フォルダを検索画面へ反映
                PrepareInitialDBState();
            }
        }

        private void ChromeBrowser_FrameLoadEnd(object sender, FrameLoadEndEventArgs e)
        {
            if (e.Frame.IsMain && e.Url.EndsWith("index.html"))
            {
                // 更新の有無をチェック
                ISAutoUpdater.Check(ApplicationEnvironment.IsPortableMode(), (args) =>
                {
                    var msg = $"新しいバージョン ({args.CurrentVersion.TrimEnd('0').TrimEnd('.')}) に更新可能です";
                    TryEvaluateJavaScriptAsync($"$('#UPDATE-LINK .message').text('{msg}'); $('#UPDATE-LINK').show();");
                });
            }
        }

        private void ChromeBrowser_IsBrowserInitializedChanged(object sender, EventArgs e)
        {
            //chromeBrowser.ShowDevTools();
            Api.App = App;
            Api.OwnerForm = this;
            AsyncApi.App = App;
            AsyncApi.OwnerForm = this;
            ChromeBrowser.MenuHandler = new MenuHandler(this, App);

            // フォルダ選択ダイアログの初期パスを設定
            //DlgDirectorySelect.SelectedPath = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        }

        internal class MenuHandler : IContextMenuHandler
        {
            public BrowserForm OwnerForm { get; set; }
            public Core.Application Application { get; set; }
            private const int ShowDevTools = 26501;
            private const int ShowDBBrowser = 26505;
            private const int GroongaDebug = 26506;
            private const int ShowDebugForm = 26502;
            private const int OpenFile = 26503;
            private const int OpenFolder = 26504;

            public MenuHandler(BrowserForm ownerForm, Core.Application app)
            {
                OwnerForm = ownerForm;
                Application = app;
            }

            private static string ResultPath(IContextMenuParams parameters)
            {
                Uri url;
                if (!parameters.TypeFlags.HasFlag(ContextMenuType.Link) ||
                    !Uri.TryCreate(parameters.LinkUrl, UriKind.Absolute, out url) ||
                    !url.Fragment.StartsWith("#FILE:", StringComparison.Ordinal)) return null;
                return Uri.UnescapeDataString(url.Fragment.Substring(6));
            }

            void IContextMenuHandler.OnBeforeContextMenu(IWebBrowser browserControl, IBrowser browser, IFrame frame, IContextMenuParams parameters, IMenuModel model)
            {
                model.Clear();
                if (!string.IsNullOrWhiteSpace(ResultPath(parameters)))
                {
                    model.AddItem((CefMenuCommand)OpenFile, "開く");
                    model.AddSeparator();
                    model.AddItem((CefMenuCommand)OpenFolder, "フォルダを開く");

                }
                else
                {
                    // テキストボックス選択時のメニュー
                    if (parameters.TypeFlags.HasFlag(ContextMenuType.Editable))
                    {
                        model.AddItem(CefMenuCommand.Copy, "コピー(&C)");
                        model.AddItem(CefMenuCommand.Cut, "切り取り(&T)");
                        model.AddItem(CefMenuCommand.Paste, "貼り付け(&P)");
                        model.AddSeparator();
                        model.AddItem(CefMenuCommand.SelectAll, "すべて選択(&A)");
                    }
                    else if (parameters.TypeFlags.HasFlag(ContextMenuType.Selection))
                    {
                        // テキスト選択時のメニュー
                        model.AddItem(CefMenuCommand.Copy, "コピー(&C)");
                    }
                    else if (Application.DebugMode)
                    {
                        model.AddItem((CefMenuCommand)ShowDevTools, "開発ツール");
                        model.AddItem((CefMenuCommand)ShowDBBrowser, "DBブラウザー(β版)");
                        model.AddItem((CefMenuCommand)GroongaDebug, "Groongaコマンド実行");
                        model.AddItem((CefMenuCommand)ShowDebugForm, "デバッグウインドウを開く");
                        model.AddSeparator();
                        model.AddItem(CefMenuCommand.ReloadNoCache, "更新");
                    }
                }
            }

            bool IContextMenuHandler.OnContextMenuCommand(IWebBrowser browserControl, IBrowser browser, IFrame frame, IContextMenuParams parameters, CefMenuCommand commandId, CefEventFlags eventFlags)
            {
                return Application.ExecuteInExceptionCatcher<bool>(() =>
                {
                    var filePath = ResultPath(parameters);
                    switch ((int)commandId)
                    {
                        case ShowDevTools:
                            break;

                        case ShowDebugForm:
                            break;

                        case OpenFile:
                            OwnerForm.InvokeOnUIThread(f => f.OpenFileByResultSelect(filePath));
                            return true;

                        case OpenFolder:
                            OwnerForm.InvokeOnUIThread(f => f.OpenFolder(filePath, false));
                            return true;
                    }

                    if ((int)commandId == ShowDevTools)
                    {
                        browser.ShowDevTools();
                    }

                    if ((int)commandId == ShowDBBrowser)
                    {
                        OwnerForm.InvokeOnUIThread((f) =>
                        {
                            var f2 = new DBBrowserForm(Application);
                            f2.Show(f);
                        });
                    }

                    if ((int)commandId == GroongaDebug)
                    {
                        OwnerForm.InvokeOnUIThread((f) =>
                        {
                            var f2 = new GroongaDebugForm() { GM = Application.GM };
                            f2.Show(f);
                        });
                    }

                    if ((int)commandId == ShowDebugForm)
                    {
                        OwnerForm.InvokeOnUIThread((f) =>
                        {
                            var f2 = new DebugForm(Application);
                            f2.Show(f);
                        });


                    }

                    return false;
                });
            }

            void IContextMenuHandler.OnContextMenuDismissed(IWebBrowser browserControl, IBrowser browser, IFrame frame)
            {

            }

            bool IContextMenuHandler.RunContextMenu(IWebBrowser browserControl, IBrowser browser, IFrame frame, IContextMenuParams parameters, IMenuModel model, IRunContextMenuCallback callback)
            {
                return false;
            }
        }

        public BrowserForm(string htmlDirPath, Core.Application app)
        {
            InitializeComponent();
            App = app;

            // Start the browser after initialize global component
            InitializeChromium(htmlDirPath);
        }

        protected virtual void SetSelectedFolderPath(string path)
        {
            var value = FolderArgument(path);
            if (value != null) TryEvaluateJavaScriptAsync($"$('#ADVSEARCH-FOLDER-PATH').val({value}); M.updateTextFields();");
        }

        internal static string FolderArgument(string path)
        {
            return string.IsNullOrWhiteSpace(path) ? null : JsonConvert.SerializeObject(path);
        }

        protected virtual void FolderDrilldown(string path)
        {
            var value = FolderArgument(path);
            if (value != null) TryEvaluateJavaScriptAsync($"folderDrilldown({value});");
        }

        protected virtual void CrawlStart(IEnumerable<string> targetDirPaths = null)
        {
            if (!App.Crawler.CanStartCrawl)
            {
                Util.ShowErrorMessage(this, "クロールを開始できません。DBの稼働状況と未確認の更新を確認してください。");
                return;
            }
            var activeOwner = Core.Application.BootingBrowserForms.FirstOrDefault(
                form => ReferenceEquals(form.App, App) && form.manualCrawlStarting);
            if (activeOwner != null || manualCrawlStarting || App.Crawler.ManualCrawlIsRunning)
            {
                var activeForm = activeOwner?.activeCrawlProgressForm ?? activeCrawlProgressForm;
                if (activeForm != null && !activeForm.IsDisposed)
                {
                    if (activeForm.WindowState == FormWindowState.Minimized)
                        activeForm.WindowState = FormWindowState.Normal;
                    activeForm.Activate();
                }
                return;
            }
            manualCrawlStarting = true;
            var shown = false;
            try
            {
                // 検索対象フォルダが存在するかどうかをチェック
                foreach (var dirPath in App.GetCrawlTargetDirPaths(targetDirPaths))
                {
                    if (!Directory.Exists(dirPath))
                    {
                        Util.ShowErrorMessage(this, $"下記の検索対象フォルダが見つかりませんでした。\n{dirPath}\n\n検索対象フォルダの設定を変更してから、再度クロールを行ってください。");
                        return;
                    }
                }

                // 実行前にDBのサイズを取得
                var dbFileSize = App.GM.GetDBFileSizeTotal();

                // ルートパスを取得
                var rootPath = Path.GetPathRoot(Path.GetFullPath(App.GM.DBDirPath));

                // ルートパスがアルファベットから始まっていれば、ローカルにDBがあるとみなし、空き容量チェック
                var driveLetter = rootPath.Substring(0, 1);
                if (Regex.IsMatch(driveLetter, "[a-zA-Z]"))
                {
                    // ドライブの空き容量を取得
                    var driveFreeSpaceSize = new DriveInfo(driveLetter).AvailableFreeSpace;

                    // ドライブの空き容量(DBサイズ分を除く)が2GB未満の場合は警告
                    if ((driveFreeSpaceSize - dbFileSize) < 1024L * 1024L * 1024L * 2L)
                    {
                        var freeSpaceByGB = Math.Round(driveFreeSpaceSize / (decimal)(1024L * 1024L * 1024L), 2);
                        var freeSpaceCaption = freeSpaceByGB.ToString() + "GB";
                        var msg = $"{driveLetter.ToUpper()}ドライブの空き容量が残り少なくなっているため\nクロールによってDBのサイズが拡大し、空き容量が無くなる可能性があります。\n(現在の空き容量: {freeSpaceCaption})\n\nクロールを実行してもよろしいですか？";
                        var res = MessageBox.Show(this, msg, "警告", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
                        if (res == DialogResult.No)
                        {
                            return;
                        }
                    }
                }

                TryEvaluateJavaScriptAsync("$('#CRAWL-START').addClass('disabled'); $('#SETTING-LINK').addClass('disabled'); refreshLastCrawlTimeCaption();");

                var f = new CrawlProgressForm(App, cancelRequestingCallback: () =>
                {
                    TryEvaluateJavaScriptAsync("displayCrawlInterruptingMessageIfTakeLongTime();");
                }, stoppedCallback: () =>
                {
                    manualCrawlStarting = false;
                    activeCrawlProgressForm = null;
                    if (IsDisposed) return;
                    TryEvaluateJavaScriptAsync("$('#CRAWL-START').removeClass('disabled'); $('#SETTING-LINK').removeClass('disabled'); refreshLastCrawlTimeCaption();");
                })
                {
                    TargetDirPaths = targetDirPaths
                };
                activeCrawlProgressForm = f;
                f.Show(this);
                shown = true;
            }
            finally
            {
                if (!shown)
                {
                    manualCrawlStarting = false;
                    activeCrawlProgressForm?.Dispose();
                    activeCrawlProgressForm = null;
                    TryEvaluateJavaScriptAsync("$('#CRAWL-START').removeClass('disabled'); $('#SETTING-LINK').removeClass('disabled');");
                }
            }

        }


        public virtual string SelectDirectory()
        {
            using (var dialog = new CommonOpenFileDialog())
            {
                dialog.IsFolderPicker = true;
                var ret = dialog.ShowDialog();

                if (ret == CommonFileDialogResult.Ok)
                {
                    return dialog.FileName;
                }
            }
            return null;
            //using (var dialog = new DirectoryAddDialog())
            //{
            //    if (dialog.ShowDialog(this) == DialogResult.OK)
            //    {
            //        return dialog.InputDirectoryPath;
            //    }
            //}

            //if (DlgDirectorySelect.ShowDialog(this) == DialogResult.OK)
            //{
            //    ret = DlgDirectorySelect.SelectedPath;
            //}

            //return null;
        }

        /// <summary>
        /// 指定したファイルを開き、同時に対応するレコードの最終選択日付を更新
        /// </summary>
        public virtual void OpenFileByResultSelect(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                Util.ShowErrorMessage(this,
                    "ファイルが存在しません。\n前回のクロール後に、移動または削除された可能性があるため、再度クロールを実行してください。"
                );
                return;
            }

            // ファイルパスがWindowsの標準最大長を超えている場合は確認
            if (path.Length > SystemConst.WindowsMaxPath)
            {
                if (!Util.Confirm($"ファイルパスが{SystemConst.WindowsMaxPath}文字を越えているため、このファイルを正しく開けない可能性があります。\n（エクスプローラを含む多くのアプリケーションでは、{SystemConst.WindowsMaxPath}文字を超えるパスのファイルを正しく扱えません）\n\n開いてもよろしいですか？"))
                {
                    return;
                }
            }

            // ファイルを開く
            // 例外発生時はエラーダイアログ表示
            try
            {
                Process.Start(path);
            }
            catch (Exception ex)
            {
                App.Logger.Error(ex);
                Util.ShowErrorMessage(this, $"下記のエラーにより、ファイルを開くことができませんでした。\n\n{ex.Message}");
                return;
            }

            if (App.GM.RecoveryRequired) return;
            try
            {
                // 検索後に削除された行や旧版のキーに対し、履歴だけの新規行を作らない。
                var matches = App.GM.Select(Table.Documents, outputColumns: new[] { Column.Documents.KEY },
                    filter: Util.DocumentFilter(path, false), limit: 2).SearchResult;
                if (matches.NHits != 1 || matches.Records.Count != 1) return;
                var valueDict = new Dictionary<string, object>
                {
                    [Column.Documents.KEY] = matches.Records[0].Key,
                    [Column.Documents.RESULT_SELECTED_AT] = Groonga.Util.ToUnixTime(DateTime.Now)
                };
                App.GM.Load(table: Table.Documents, values: new[] { valueDict });
            }
            catch (GroongaFailure ex) when (ex.IsExpected)
            {
                Util.ShowErrorMessage(this, "ファイルを開きましたが、選択履歴を保存できません。" + ex.Guidance);
            }
        }

        public void OpenFolder(string path, bool selectFile = true)
        {
            var error = TryOpenFolder(path, selectFile, dir => Directory.Exists(dir), file => File.Exists(file),
                dir => Process.Start(dir), file => Process.Start("explorer.exe", $"/select,\"{file}\""));
            if (error != null) Util.ShowErrorMessage(this, error);
        }

        internal static string TryOpenFolder(string path, bool selectFile, Func<string, bool> directoryExists,
            Func<string, bool> fileExists, Action<string> open, Action<string> select)
        {
            const string unavailable = "フォルダを開けません。移動や削除、アクセス権、ネットワーク接続を確認してください。";
            try
            {
                if (string.IsNullOrWhiteSpace(path) || path.IndexOfAny(new[] { '\0', '"' }) >= 0 ||
                    !Path.IsPathRooted(path)) return unavailable;
                var parent = Path.GetDirectoryName(path);
                if (string.IsNullOrWhiteSpace(parent) || !directoryExists(parent)) return unavailable;
                if (selectFile)
                {
                    if (!fileExists(path)) return "ファイルが見つかりません。移動や削除、アクセス権を確認してください。";
                    select(path);
                }
                else open(parent);
                return null;
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception || ex is System.IO.IOException ||
                ex is UnauthorizedAccessException || ex is System.Security.SecurityException ||
                ex is ArgumentException || ex is NotSupportedException || ex is InvalidOperationException)
            {
                return unavailable + "\n" + ex.Message;
            }
        }

        public virtual void InvokeOnUIThread(Action<BrowserForm> act)
        {
            // UI側スレッドで処理実行

            Invoke((MethodInvoker)delegate
            {
                App.ExecuteInExceptionCatcher(() =>
                {
                    act.Invoke(this);
                });
            });
        }

        /// <summary>
        /// 指定したJavaScriptを非同期に実行する（CefSharpが実行可能と判断した場合のみ）
        /// </summary>
        /// <returns>実行成功...true / 実行失敗...false</returns>
        public bool TryEvaluateJavaScriptAsync(string script)
        {
            if (ChromeBrowser.CanExecuteJavascriptInMainFrame)
            {
                ChromeBrowser.EvaluateScriptAsync(script);
                return true;
            }
            else
            {
                return false;
            }
        }

        /// <summary>
        /// 設定画面を表示中かどうか
        /// </summary>
        public bool SettingScreenShowing
        {
            get
            {
                return ChromeBrowser.Address.EndsWith("setting.html");
            }
        }

        #region フォームイベント

        private void BrowserForm_Load(object sender, EventArgs e)
        {
            if (App.DebugMode)
            {
                Text = $"Inazuma Search {ApplicationEnvironment.GetVersionCaption()} [Debug Mode]";
            }
            App.Crawler.AlwaysCrawlProgress.ProgressChanged += AlwaysCrawlProgress_ProgressChanged;
        }

        private void BrowserForm_Shown(object sender, EventArgs e)
        {
            // 表示時にアクティブにする
            Activate();

            // 最前面への表示固定をオフ
            // ※初期状態では最前面固定としておくことで、必ずフォアグラウンドに表示されるようにする
            TopMost = false;
        }

        private void BrowserForm_FormClosed(object sender, FormClosedEventArgs e)
        {
            // 閉じたフォームへの進捗通知を停止
            App.Crawler.AlwaysCrawlProgress.ProgressChanged -= AlwaysCrawlProgress_ProgressChanged;

            // 起動中のフォーム一覧から削除
            Core.Application.BootingBrowserForms.Remove(this);

            // 常駐クロールモードでない場合は、全フォームを閉じたタイミングで終了
            if (!App.UserSettings.AlwaysCrawlMode && Core.Application.BootingBrowserForms.Count == 0)
            {
                System.Windows.Forms.Application.Exit();
            }
        }

        #endregion

        private void AlwaysCrawlProgress_ProgressChanged(object sender, ProgressState state)
        {
            // 進捗通知は別スレッドから届くため、表示の更新をUIスレッドへ渡す
            if (!IsHandleCreated || IsDisposed) return;
            if (InvokeRequired)
            {
                try
                {
                    BeginInvoke((MethodInvoker)(() => AlwaysCrawlProgress_ProgressChanged(sender, state)));
                }
                catch (InvalidOperationException)
                {
                    // 通知を渡す直前にフォームが閉じられた場合は破棄する
                }
                return;
            }

            AlwaysCrawlProgressTick++;
            if (AlwaysCrawlProgressTick >= AlwaysCrawlProgressTickEnd) AlwaysCrawlProgressTick = 0;

            // 設定画面を表示中の場合、一部ステップ時にカウント表示を更新
            if (SettingScreenShowing)
            {
                switch (state.CurrentStep)
                {
                    case ProgressState.Step.RecordUpdateEnd:
                    case ProgressState.Step.PurgeProcessEnd:
                    case ProgressState.Step.AlwaysCrawlDBDocumentDeleteBegin:
                        // 前回から1秒以上経っている場合のみ更新
                        if (LastUpdatedCountDataInSettingPage == null || (DateTime.Now - LastUpdatedCountDataInSettingPage.Value).TotalMilliseconds >= 1000)
                        {
                            TryEvaluateJavaScriptAsync("updateCountsAsync();");
                            LastUpdatedCountDataInSettingPage = DateTime.Now;
                        }
                        break;
                }
            }

            string suffix;
            if (AlwaysCrawlProgressTick < AlwaysCrawlProgressTickEnd / 3)
            {
                suffix = ".";
            }
            else if (AlwaysCrawlProgressTick < AlwaysCrawlProgressTickEnd / 3 * 2)
            {
                suffix = "..";
            }
            else
            {
                suffix = "...";
            }

            bool onProgress;
            var newCaption = GetBackgroundCrawlCaption(state.CurrentStep, state.Path, out onProgress);
            if (newCaption != null)
            {
                if (!string.IsNullOrEmpty(newCaption) && onProgress) newCaption += suffix;
                StlBackgroundCrawl.Text = newCaption;
            }
        }

        protected virtual string GetBackgroundCrawlCaption(ProgressState.Step currentStep, string path, out bool onProgress)
        {
            onProgress = true;

            // デバッグモードかどうかにかかわらず共通の表示
            switch (currentStep)
            {
                case ProgressState.Step.AlwaysCrawlBegin:
                    onProgress = false;
                    return "";

                case ProgressState.Step.Finish:
                    onProgress = false;
                    return $"常駐クロール: 更新済";

                case ProgressState.Step.AlwaysCrawlEnd:
                    onProgress = false;
                    return "";

                default:
                    // 上記以外はスキップ
                    break;
            }


            if (App.DebugMode)
            {
                // デバッグモード時のみの表示
                switch (currentStep)
                {
                    case ProgressState.Step.RecordUpdateCheckBegin:
                        return $"常駐クロール: 文書ファイルを検索中 ({Path.GetDirectoryName(path)})";

                    case ProgressState.Step.RecordUpdateBegin:
                        return $"常駐クロール: 文書データ登録中 ({path})";

                    case ProgressState.Step.PurgeBegin:
                        return $"常駐クロール: 存在しない文書データを削除中";

                    case ProgressState.Step.AlwaysCrawlDBDocumentDeleteBegin:
                    case ProgressState.Step.AlwaysCrawlDBDirectoryDeleteBegin:
                        return $"常駐クロール: 文書データを削除中 ({path})";
                    default:
                        // 上記以外はスキップ
                        return null;
                }
            }
            else
            {
                // 通常モード時のみの表示
                switch (currentStep)
                {
                    case ProgressState.Step.RecordUpdateCheckBegin:
                    case ProgressState.Step.RecordUpdateBegin:
                    case ProgressState.Step.PurgeBegin:
                    case ProgressState.Step.AlwaysCrawlDBDocumentDeleteBegin:
                    case ProgressState.Step.AlwaysCrawlDBDirectoryDeleteBegin:
                        return $"常駐クロール: 文書ファイルの情報を更新中";
                    default:
                        // 上記以外はスキップ
                        return null;
                }
            }
        }
    }


}
