using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using Newtonsoft.Json;
using Semver;

namespace InazumaSearch.Core
{
    public class UserSetting
    {
        public const int CurrentSettingVersion = 3;

        public static string LastLoadedUserUuid { get; set; }

        public class TargetFolderType
        {
            public const string DocumentFile = "document_file";
            public const string Mail = "mail";
        }


        public class TargetFolder
        {
            // 画面表示後に同じパスが再登録された場合も区別する。設定ファイルには保存しない。
            internal string Revision { get; } = Guid.NewGuid().ToString("N");
            public virtual string Type { get; set; }
            public virtual string Path { get; set; }
            public virtual string Label { get; set; }

            /// <summary>
            /// そのフォルダに対する無視設定（行のコレクション）
            /// </summary>
            public virtual List<string> IgnoreSettingLines { get; set; } = new List<string>();
        }

        public class Extension
        {
            public virtual string ExtName { get; set; }
            public virtual string Label { get; set; }
        }

        public class PlainData
        {
            public virtual string UserUuid { get; set; }
            public virtual int SettingVersion { get; set; } = CurrentSettingVersion;
            public virtual List<TargetFolder> TargetFolders { get; set; } = new List<TargetFolder>();
            public virtual DateTime? LastCrawlTime { get; set; } = null;
            public virtual bool AlwaysCrawlMode { get; set; } = false;
            public virtual bool StartUp { get; set; } = false;
            public virtual string LastBootVersion { get; set; } = null;
            /// <summary>記号検索用DB更新の起動時確認を表示済みかどうか</summary>
            public virtual bool SymbolIndexMigrationPrompted { get; set; } = false;
            public virtual List<Extension> TextExtensions { get; set; } = new List<Extension>();
            public virtual string DocumentDBDirPath { get; set; } = null;
            public virtual string LastSelectedSearchTargetDirPath { get; set; } = null;
            public virtual List<string> LastExcludingDirPaths { get; set; } = null;
            public virtual int DisplayPageSizeForNormalView { get; set; } = 20;
            public virtual int DisplayPageSizeForListView { get; set; } = 100;
            public virtual int DocumentExtractTimeoutSecond { get; set; } = 15;
            public virtual int TextFileMaxSizeByMB { get; set; } = 200;
            public virtual bool DisplaySearchProcessTime { get; set; } = false;
        }

        public class Store
        {
            public string SettingFilePath { get; protected set; }

            public PlainData PlainData { get; protected set; } = new PlainData();

            public Store(string filePath)
            {
                SettingFilePath = filePath;
            }

            private readonly object saveLock = new object();
            internal readonly object FolderLock = new object();

            public virtual void Save()
            {
                lock (saveLock) SaveCore();
            }

            private void SaveCore()
            {
                var dir = Path.GetDirectoryName(SettingFilePath);
                Directory.CreateDirectory(dir);
                var temp = Path.Combine(dir, Path.GetRandomFileName());
                var json = JsonConvert.SerializeObject(PlainData);
                var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                try
                {
                    using (stream)
                    {
                        var bytes = System.Text.Encoding.UTF8.GetBytes(json);
                        stream.Write(bytes, 0, bytes.Length);
                        stream.Flush(true);
                    }
                    ReadSettings(temp);
                    if (File.Exists(SettingFilePath)) File.Replace(temp, SettingFilePath, SettingFilePath + ".bak");
                    else File.Move(temp, SettingFilePath);
                }
                finally { File.Delete(temp); }
            }

            private static PlainData ReadSettings(string path)
            {
                var data = JsonConvert.DeserializeObject<PlainData>(File.ReadAllText(path));
                SemVersion version;
                if (data == null || (data.LastBootVersion != null && !SemVersion.TryParse(data.LastBootVersion, out version)) ||
                    data.TargetFolders == null || data.TargetFolders.Any(f =>
                        f == null || string.IsNullOrWhiteSpace(f.Path) || f.IgnoreSettingLines == null) ||
                    (data.SettingVersion > 2 && (data.TextExtensions == null || data.TextExtensions.Any(e => e == null))))
                    throw new InvalidDataException("設定ファイルの内容が不正です。");
                return data;
            }

            public void Load()
            {
                PlainData = ReadSettings(SettingFilePath);

                // 補正
                foreach (var f in TargetFolders)
                {
                    if (f.Type == null) f.Type = TargetFolderType.DocumentFile;
                }

                // 設定ファイルバージョンが2以下であれば、テキスト拡張子を設定
                if (PlainData.SettingVersion <= 2)
                {
                    PlainData.TextExtensions = new List<Extension>(new[] { new Extension() { ExtName = "txt", Label = "テキスト" } });
                }

                // UUIDをスタティック変数に設定 (エラー情報送信用)
                UserSetting.LastLoadedUserUuid = UserUuid;

                // 設定オブジェクトのバージョンを更新
                PlainData.SettingVersion = CurrentSettingVersion;
            }

            public static Store Setup(string settingFilePath)
            {
                var store = new Store(Path.GetFullPath(settingFilePath));

                // ファイルが存在しない場合は、ユーザーIDを生成して新規ファイルを作成
                if (!File.Exists(store.SettingFilePath))
                {
                    if (File.Exists(store.SettingFilePath + ".bak"))
                        throw new InvalidDataException("設定のバックアップが残っています。");
                    store.PlainData.UserUuid = Guid.NewGuid().ToString();
                    store.Save();
                }

                // 設定ファイルの読み込み
                store.Load();

                // 設定オブジェクトを返す
                return store;
            }

            /// <summary>
            /// 文書データのキーを受け取り、その値を元に「その文書を含んでいるすべての対象フォルダ情報」を取得する
            /// </summary>
            /// <param name="key"></param>
            public virtual IEnumerable<TargetFolder> FindTargetFoldersFromDocumentKey(string key)
            {
                var folders = TargetFolders.Where((f) => key.StartsWith(Util.MakeDocumentDirKeyPrefix(f.Path), StringComparison.Ordinal));
                return folders;
            }


            #region 個別のユーザー設定値プロパティ

            /// <summary>
            /// 前回起動した最終バージョン。0.17.0以降での起動時のみセットされている（それより前のバージョンではnull）
            /// </summary>
            public SemVersion LastBootVersion { get { return (PlainData.LastBootVersion == null ? null : SemVersion.Parse(PlainData.LastBootVersion)); } }

            /// <summary>
            /// 検索対象フォルダリスト
            /// </summary>
            public List<TargetFolder> TargetFolders { get { return PlainData.TargetFolders; } }

            /// <summary>
            /// 検索対象フォルダリストの設定
            /// </summary>
            public void SaveTargetFolders(List<TargetFolder> folders)
            {
                lock (saveLock)
                {
                    var previous = TargetFolders;
                    PlainData.TargetFolders = folders;
                    try { Save(); }
                    catch
                    {
                        PlainData.TargetFolders = previous;
                        throw;
                    }
                }
            }

            internal static string FolderKey(string path)
            {
                if (string.IsNullOrWhiteSpace(path)) return null;
                var key = path.Replace('/', '\\').TrimEnd('\\');
                // ドライブ相対パス C: とルート C:\ を区別する。
                return key.Length == 2 && key[1] == ':' && path.Length > 2 ? key + "\\" : key;
            }

            internal bool TryAddFolder(TargetFolder folder)
            {
                lock (FolderLock)
                {
                    var key = FolderKey(folder.Path);
                    if (string.IsNullOrEmpty(key) || TargetFolders.Any(f =>
                        string.Equals(FolderKey(f.Path), key, StringComparison.OrdinalIgnoreCase))) return false;
                    SaveTargetFolders(new List<TargetFolder>(TargetFolders) { folder });
                    return true;
                }
            }

            internal TargetFolder FindFolder(string path, string revision)
            {
                var key = FolderKey(path);
                if (string.IsNullOrEmpty(key)) return null;
                return TargetFolders.FirstOrDefault(f => f.Revision == revision &&
                    string.Equals(FolderKey(f.Path), key, StringComparison.OrdinalIgnoreCase));
            }

            // 一部だけ残っていても古い選択全体を無効にする。空の選択を全件扱いしない。
            internal string[] ResolveCrawlSelection(string[] revisions)
            {
                var folders = TargetFolders.Where(f => f.Type == TargetFolderType.DocumentFile).ToList();
                if (revisions == null || revisions.Length == 0) return null;
                var selected = new HashSet<string>(revisions, StringComparer.Ordinal);
                var paths = folders.Where(f => selected.Contains(f.Revision)).Select(f => f.Path).ToArray();
                return paths.Length == revisions.Length ? paths : null;
            }

            internal bool TryDeleteFolder(string path, string revision)
            {
                lock (FolderLock)
                {
                    var target = FindFolder(path, revision);
                    if (target == null) return false;
                    var folders = new List<TargetFolder>(TargetFolders);
                    folders.Remove(target);
                    SaveTargetFolders(folders);
                    return true;
                }
            }

            internal TargetFolder ChangeIgnoreSettings(string path, string revision, IEnumerable<string> lines, bool append)
            {
                lock (FolderLock)
                {
                    var target = FindFolder(path, revision);
                    if (target == null) return null;
                    var replacement = new TargetFolder
                    {
                        Path = target.Path, Type = target.Type, Label = target.Label,
                        IgnoreSettingLines = (append ? target.IgnoreSettingLines.Concat(lines) : lines).ToList()
                    };
                    var folders = new List<TargetFolder>(TargetFolders);
                    folders[folders.IndexOf(target)] = replacement;
                    SaveTargetFolders(folders);
                    return replacement;
                }
            }

            internal string ChangeLabel(string path, string revision, string label, Func<Action> prepareUpdate)
            {
                lock (FolderLock)
                {
                    var target = FindFolder(path, revision);
                    if (target == null) return null;
                    var updateDocuments = prepareUpdate();
                    var replacement = new TargetFolder { Path = target.Path, Type = target.Type,
                        Label = label, IgnoreSettingLines = target.IgnoreSettingLines };
                    var folders = new List<TargetFolder>(TargetFolders);
                    folders[folders.IndexOf(target)] = replacement;
                    SaveTargetFolders(folders);
                    // DB反映が不明な場合も保存した設定を正とし、再送しない。
                    updateDocuments();
                    return replacement.Revision;
                }
            }

            /// <summary>
            /// 最終クロール日時
            /// </summary>
            public DateTime? LastCrawlTime { get { return PlainData.LastCrawlTime; } }


            /// <summary>
            /// 常駐クロールモード
            /// </summary>
            public bool AlwaysCrawlMode { get { return PlainData.AlwaysCrawlMode; } }

            /// <summary>
            /// 常駐クロールモードの設定
            /// </summary>
            public void SaveAlwaysCrawlMode(bool value)
            {
                PlainData.AlwaysCrawlMode = value;
                Save();
            }

            /// <summary>
            /// スタートアップ起動
            /// </summary>
            public bool StartUp { get { return PlainData.StartUp; } }

            /// <summary>
            /// スタートアップ起動の設定
            /// </summary>
            public void SaveStartUp(bool value)
            {
                PlainData.StartUp = value;
                Save();
            }

            /// <summary>
            /// テキストファイルとして登録する拡張子
            /// </summary>
            public List<Extension> TextExtensions { get { return PlainData.TextExtensions; } }

            /// <summary>
            /// テキストファイルとして登録する拡張子の設定
            /// </summary>
            public void SaveTextExtNames(List<Extension> value)
            {
                PlainData.TextExtensions = value;
                Save();
            }

            /// <summary>
            /// 文書DB保存先パス（未設定時は初期フォルダへ保存）
            /// </summary>
            public string DocumentDBDirPath { get { return PlainData.DocumentDBDirPath; } }

            /// <summary>
            /// 文書DB保存先パスの設定
            /// </summary>
            public void SaveDocumentDBDirPath(string value)
            {
                lock (saveLock)
                {
                    var previous = PlainData.DocumentDBDirPath;
                    PlainData.DocumentDBDirPath = value;
                    try { Save(); }
                    catch
                    {
                        PlainData.DocumentDBDirPath = previous;
                        throw;
                    }
                }
            }

            /// <summary>
            /// ユーザー識別用ID
            /// </summary>
            public string UserUuid { get { return PlainData.UserUuid; } }

            /// <summary>
            /// 最後に選択した検索対象フォルダパス
            /// </summary>
            public string LastSelectedSearchTargetDirPath { get { return PlainData.LastSelectedSearchTargetDirPath; } }

            /// <summary>
            /// 最後に選択した検索対象フォルダパスを設定する
            /// </summary>
            public void SaveLastSelectedSearchTargetDirPath(string value)
            {
                PlainData.LastSelectedSearchTargetDirPath = value;
                Save();
            }

            /// <summary>
            /// 最後にクロールした時、選択から除外した検索対象フォルダ一覧。指定なし時（設定された検索対象フォルダが1件しかない場合含む）はnull
            /// </summary>
            public List<string> LastExcludingDirPaths { get { return PlainData.LastExcludingDirPaths; } }

            /// <summary>
            /// 一度に表示する検索結果件数（通常表示）
            /// </summary>
            public int DisplayPageSizeForNormalView { get { return PlainData.DisplayPageSizeForNormalView; } }

            /// <summary>
            /// 一度に表示する検索結果件数の設定（通常表示）
            /// </summary>
            public void SaveDisplayPageSizeForNormalView(int value)
            {
                PlainData.DisplayPageSizeForNormalView = value;
                Save();
            }

            /// <summary>
            /// 一度に表示する検索結果件数（一覧表示）
            /// </summary>
            public int DisplayPageSizeForListView { get { return PlainData.DisplayPageSizeForListView; } }

            /// <summary>
            /// 一度に表示する検索結果件数の設定（一覧表示）
            /// </summary>
            public void SaveDisplayPageSizeForListView(int value)
            {
                PlainData.DisplayPageSizeForListView = value;
                Save();
            }

            /// <summary>
            /// 文書データ抽出処理のタイムアウト時間（秒）
            /// </summary>
            public int DocumentExtractTimeoutSecond { get { return PlainData.DocumentExtractTimeoutSecond; } }

            /// <summary>
            /// 文書データ抽出処理のタイムアウト時間を設定
            /// </summary>
            public void SaveDocumentExtractTimeoutSecond(int value)
            {
                PlainData.DocumentExtractTimeoutSecond = value;
                Save();
            }

            /// <summary>
            /// テキストファイルの最大登録可能サイズ（MB）
            /// </summary>
            public int TextFileMaxSizeByMB { get { return PlainData.TextFileMaxSizeByMB; } }

            /// <summary>
            /// テキストファイルの最大登録可能サイズ（MB）を設定
            /// </summary>
            public void SaveTextFileMaxSizeByMB(int value)
            {
                PlainData.TextFileMaxSizeByMB = value;
                Save();
            }

            /// <summary>
            /// 検索処理時間の表示
            /// </summary>
            public bool DisplaySearchProcessTime { get { return PlainData.DisplaySearchProcessTime; } }

            /// <summary>
            /// 検索処理時間の表示ON/OFFの設定
            /// </summary>
            public void SaveDisplaySearchProcessTime(bool value)
            {
                PlainData.DisplaySearchProcessTime = value;
                Save();
            }


            #endregion

            #region 一括更新処理

            /// <summary>
            /// 起動完了時に最終起動バージョンを保存
            /// </summary>
            public void SaveOnAfterBoot()
            {
                PlainData.LastBootVersion = ApplicationEnvironment.GetVersion().ToString();
                Save();
            }

            /// <summary>
            /// クロール実行時の更新
            /// </summary>
            /// <param name="crawlTime">クロール日時</param>
            /// <param name="selectedTargetDirPaths">検索対象として選択したフォルダパス一覧。指定なし時（設定された検索対象フォルダが1件しかない場合含む）はnull</param>
            public void SaveOnCrawl(DateTime crawlTime, IEnumerable<string> selectedTargetDirPaths = null)
            {
                PlainData.LastCrawlTime = crawlTime;
                if (selectedTargetDirPaths != null)
                {
                    // 「選択から除外されたフォルダパスの一覧」を記憶
                    var settingDirPaths = TargetFolders.Select(f => f.Path);
                    PlainData.LastExcludingDirPaths = settingDirPaths.Except(selectedTargetDirPaths).ToList();
                }
                else
                {
                    PlainData.LastExcludingDirPaths = null;
                }
                Save();
            }

            #endregion
        }
    }
}
