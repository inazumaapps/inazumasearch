using System;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Forms;
using Alphaleonis.Win32.Filesystem;

namespace InazumaSearch.Core
{
    public class Util
    {
        /// <summary>
        /// ファイルのフルパスからDocumentsテーブルのキー文字列を生成
        /// </summary>
        public static string MakeDocumentFileKey(string fullPath)
        {
            return "f:" + fullPath.ToLowerInvariant();
        }

        // 旧版は実行時の地域設定で小文字化していた。保存パスから再現できるキーだけを許可する。
        internal static bool MatchesDocumentKey(string key, string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            return key == MakeDocumentFileKey(path) ||
                key == "f:" + path.ToLower(System.Globalization.CultureInfo.GetCultureInfo("tr-TR")) ||
                key == "f:" + path.ToLower(System.Globalization.CultureInfo.GetCultureInfo("ja-JP"));
        }

        // 旧キーで登録された行も取得する。異なるパスの旧キー候補を誤削除しないよう
        // 追加の候補は保存パスとも照合する。
        internal static string DocumentFilter(string path, bool directory)
        {
            if (directory && !path.EndsWith(@"\")) path += @"\";
            var op = directory ? "@^" : "==";
            // file_path の全文索引ではパスの前方一致が欠落するので、ディレクトリには folder_path を使う。
            var column = directory ? Column.Documents.FOLDER_PATH : Column.Documents.FILE_PATH;
            var current = MakeDocumentFileKey(path);
            var filter = $"{Column.Documents.KEY} {op} {Groonga.Util.EscapeForScriptStringValue(current)}";
            if (path.IndexOfAny(new[] { 'I', 'İ' }) < 0) return filter;
            var previous = "f:" + path.ToLower(System.Globalization.CultureInfo.GetCultureInfo("tr-TR"));
            var ordinary = "f:" + path.ToLower(System.Globalization.CultureInfo.GetCultureInfo("ja-JP"));
            foreach (var key in new System.Collections.Generic.HashSet<string> { previous, ordinary })
            {
                if (key == current) continue;
                filter += $" || ({Column.Documents.KEY} {op} {Groonga.Util.EscapeForScriptStringValue(key)}" +
                    $" && {column} {op} {Groonga.Util.EscapeForScriptStringValue(path)})";
            }
            return "(" + filter + ")";
        }

        /// <summary>
        /// フォルダのフルパスからDocumentsテーブルを検索するためのキー文字列プレフィックスを生成
        /// このプレフィックスで前方一致検索を行うことで、「指定したフォルダ内の全文書ファイル」を取得可能
        /// </summary>
        public static string MakeDocumentDirKeyPrefix(string dirPath)
        {
            // 名前が部分一致する別のフォルダを誤って検索対象としないように、フォルダパスの最後に\を付ける
            // （ただし、ドライブ直下の場合はすでに「C:\」のようなパスとなっているため、それも考慮）
            var lowerPath = dirPath.ToLowerInvariant();
            if (!lowerPath.EndsWith(@"\")) lowerPath = lowerPath + @"\";
            return "f:" + lowerPath;
        }

        /// <summary>
        /// 16進数の文字列形式でハッシュを算出
        /// </summary>
        /// <param name="source"></param>
        /// <returns></returns>
        public static string HexDigest(HashAlgorithm cryptProvider, string source)
        {
            var digest = cryptProvider.ComputeHash(Encoding.UTF8.GetBytes(source));
            return BitConverter.ToString(digest).ToLower().Replace("-", "");
        }

        #region ダイアログボックス表示

        public static void ShowInformationMessage(string message)
        {
            MessageBox.Show(message, "情報", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        public static void ShowInformationMessage(IWin32Window owner, string message)
        {
            MessageBox.Show(owner, message, "情報", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        public static void ShowErrorMessage(string message)
        {
            MessageBox.Show(message, "エラー", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        public static void ShowErrorMessage(IWin32Window owner, string message)
        {
            MessageBox.Show(owner, message, "エラー", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }

        public static bool Confirm(string message, bool defaultNo = false)
        {
            var res = MessageBox.Show(
                  message
                , "確認"
                , MessageBoxButtons.YesNo
                , MessageBoxIcon.Warning
                , (defaultNo ? MessageBoxDefaultButton.Button2 : MessageBoxDefaultButton.Button1));

            return (res == DialogResult.Yes);
        }

        public static bool Confirm(IWin32Window owner, string message, bool defaultNo = false)
        {
            var res = MessageBox.Show(owner
                , message
                , "確認"
                , MessageBoxButtons.YesNo
                , MessageBoxIcon.Warning
                , (defaultNo ? MessageBoxDefaultButton.Button2 : MessageBoxDefaultButton.Button1));

            return (res == DialogResult.Yes);
        }

        #endregion

        #region 文字列フォーマット

        /// <summary>
        /// ファイルサイズをフォーマット　※値に応じて、B / KB / MB / GBのうち適切な単位を自動選択する
        /// </summary>
        public static string FormatFileSize(long size)
        {
            if (size >= 1024 * 1024 * 1024)
            {
                // 1GB以上
                return FormatFileSizeByGB(size);
            }
            else if (size >= 1024 * 1024)
            {
                // 1MB以上
                return FormatFileSizeByMB(size);
            }
            else if (size >= 1024)
            {
                // 1KB以上
                return FormatFileSizeByKB(size);
            }
            else
            {
                // 上記以外
                return string.Format("{0:#,0} B", size);
            }
        }

        /// <summary>
        /// ファイルサイズをKB単位でフォーマット
        /// </summary>
        public static string FormatFileSizeByKB(long size)
        {
            // KB単位で表記 (小数点以下切り上げ)
            var byKB = Math.Ceiling((decimal)size / (decimal)1024);

            return string.Format("{0:#,0} KB", byKB);
        }

        /// <summary>
        /// ファイルサイズをMB単位でフォーマット
        /// </summary>
        public static string FormatFileSizeByMB(long size)
        {
            // MB単位で表記 (小数点以下切り上げ)
            var byMB = Math.Ceiling((decimal)size / (decimal)1024 / (decimal)1024);

            return string.Format("{0:#,0} MB", byMB);
        }

        /// <summary>
        /// ファイルサイズをGB単位でフォーマット
        /// </summary>
        public static string FormatFileSizeByGB(long size)
        {
            // GB単位で表記 (小数点第二位まで)
            var byGB = Math.Round((decimal)size / (decimal)1024 / (decimal)1024 / (decimal)1024, 2);

            return string.Format("{0:#,0.00} GB", byGB);
        }

        #endregion

        #region ファイル・フォルダに対する一括操作

        /// <summary>
        /// フォルダ内直下のファイルすべてに対して処理 (ファイル一覧の取得時や、ファイルへの処理時に例外が発生した場合は無視)
        /// </summary>
        /// <exception cref="OperationCanceledException">処理中にユーザーによって操作がキャンセルされた場合に発生（この例外のみ無視せず、外部にthrowする）</exception>
        public static void ApplyFiles(NLog.Logger logger, string folder, Action<string> fileAction)
        {
            try
            {
                foreach (var path in Directory.GetFiles(folder))
                {
                    try
                    {
                        fileAction(path);
                    }
                    catch (OperationCanceledException ex)
                    {
                        // キャンセル操作の場合は外に投げる
                        throw (ex);
                    }
                    catch (Exception ex)
                    {
                        logger.Debug(ex.ToString());
                        logger.Debug($"Skip file action - {path}");
                    }
                }
            }
            catch (OperationCanceledException ex)
            {
                // キャンセル操作の場合は外に投げる
                throw (ex);
            }
            catch (Exception ex)
            {
                logger.Debug(ex.ToString());
                logger.Debug($"Ignore dir - {folder}");
            }
        }

        /// <summary>
        /// 直下の子ディレクトリすべてに対して処理 (フォルダ一覧の取得時や、フォルダへの処理時に例外が発生した場合は無視)
        /// </summary>
        /// <exception cref="OperationCanceledException">処理中にユーザーによって操作がキャンセルされた場合に発生（この例外のみ無視せず、外部にthrowする）</exception>
        public static void ApplySubDirectories(NLog.Logger logger, string folder, Action<string> dirAction)
        {
            try
            {
                foreach (var dir in Directory.GetDirectories(folder))
                {
                    try
                    {
                        dirAction(dir);
                    }
                    catch (OperationCanceledException ex)
                    {
                        // キャンセル操作の場合は外に投げる
                        throw (ex);
                    }
                    catch (Exception ex)
                    {
                        logger.Debug(ex.ToString());
                        logger.Debug($"Skip dir action - {dir}");
                    }
                }
            }
            catch (OperationCanceledException ex)
            {
                // キャンセル操作の場合は外に投げる
                throw (ex);
            }
            catch (Exception ex)
            {
                logger.Debug(ex.ToString());
                logger.Debug($"Ignore dir - {folder}");
            }
        }

        /// <summary>
        /// 子ディレクトリすべてに対して処理 (サブディレクトリを再帰的に検索し、例外が発生したファイルは無視する)
        /// </summary>
        /// <exception cref="OperationCanceledException">処理中にユーザーによって操作がキャンセルされた場合に発生（この例外のみ無視せず、外部にthrowする）</exception>
        /// <remarks>https://stackoverflow.com/questions/172544/ignore-folders-files-when-directory-getfiles-is-denied-access</remarks>
        public static void ApplyAllDirectories(NLog.Logger logger, string folder, Action<string> dirAction)
        {
            try
            {
                foreach (var dirPath in Directory.GetDirectories(folder))
                {
                    try
                    {
                        dirAction(dirPath);
                    }
                    catch (OperationCanceledException ex)
                    {
                        // キャンセル操作の場合は外に投げる
                        throw (ex);
                    }
                    catch (Exception ex)
                    {
                        logger.Debug(ex.ToString());
                        logger.Debug($"Skip dir action - {dirPath}");
                    }
                }
                foreach (var dirPath in Directory.GetDirectories(folder))
                {
                    ApplyAllDirectories(logger, dirPath, dirAction);
                }
            }
            catch (OperationCanceledException ex)
            {
                // キャンセル操作の場合は外に投げる
                throw (ex);
            }
            catch (Exception ex)
            {
                logger.Debug(ex.ToString());
                logger.Debug($"Ignore dir - {folder}");
            }
        }

        /// <summary>
        /// 子ファイルすべてに対して処理 (サブディレクトリを再帰的に検索し、例外が発生したファイルは無視する)
        /// </summary>
        /// <exception cref="OperationCanceledException">処理中にユーザーによって操作がキャンセルされた場合に発生（この例外のみ無視せず、外部にthrowする）</exception>
        /// <remarks>https://stackoverflow.com/questions/172544/ignore-folders-files-when-directory-getfiles-is-denied-access</remarks>
        public static void ApplyAllFiles(NLog.Logger logger, string dirPath, Action<string> fileAction)
        {
            try
            {
                foreach (var filePath in Directory.GetFiles(dirPath))
                {
                    try
                    {
                        fileAction(filePath);
                    }
                    catch (OperationCanceledException ex)
                    {
                        // キャンセル操作の場合は外に投げる
                        throw (ex);
                    }
                    catch (Exception ex)
                    {
                        logger.Debug(ex.ToString());
                        logger.Debug($"Skip file action - {filePath}");
                    }
                }
                foreach (var subDir in Directory.GetDirectories(dirPath))
                {
                    ApplyAllFiles(logger, subDir, fileAction);
                }
            }
            catch (OperationCanceledException ex)
            {
                // キャンセル操作の場合は外に投げる
                throw (ex);
            }
            catch (Exception ex)
            {
                logger.Debug(ex.ToString());
                logger.Debug($"Ignore dir - {dirPath}");
            }
        }

        #endregion

    }
}
