using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Alphaleonis.Win32.Filesystem;

namespace InazumaSearch.Core.Crawl.Work
{
    /// <summary>不完全な改名通知を受けた監視ルートだけを再照合する。</summary>
    internal sealed class RenameReconciliation : WorkBase
    {
        private readonly string root;

        internal RenameReconciliation(Application app, string root) : base(app, true)
        {
            this.root = root;
        }

        public override bool Equals(IWork other) => ReferenceEquals(this, other);

        public override void ExecuteMain(Stack<IWork> workStack, Result crawlResult,
            CancellationToken cToken, IProgress<ProgressState> progress = null)
        {
            // 通常の部分クロールと違い、設定外の文書を検索・削除しない。
            var prefix = Util.MakeDocumentDirKeyPrefix(root);
            var filter = $"{Column.Documents.KEY} @^ {Groonga.Util.EscapeForScriptStringValue(prefix)}";
            progress?.Report(new ProgressState { CurrentStep = ProgressState.Step.RecordUpdateProcessBegin, Path = root });
            var records = ReadDocumentRecords(filter, cToken);
            var ignore = _app.GetIgnoreSettings();
            workStack.Push(new DirectoryCrawl(_app, true, root, ignore, records) { RequireCompleteScan = true });

            // ルート専用のスタックと結果で、子ワークを含む走査を完了してから削除する。
            while (workStack.Count != 0)
            {
                cToken.ThrowIfCancellationRequested();
                var work = workStack.Pop();
                var update = work as DocumentFileUpdate;
                if (update != null)
                {
                    // 大文字・小文字だけの改名でも、更新日時とサイズによるスキップを防ぐ。
                    var key = Util.MakeDocumentFileKey(update.FilePath);
                    Groonga.RecordSet.Record record;
                    if (records.TryGetValue(key, out record) &&
                        record.GetTextValue(Column.Documents.FILE_PATH) != update.FilePath)
                        records.Remove(key);
                }
                work.Execute(workStack, crawlResult, cToken, progress);
                if (update != null && !crawlResult.FoundTargetFilePathSet.Contains(update.FilePath))
                {
                    // Exists が false になる場合や、列挙後にメタデータを取得できなかった場合。
                    throw new System.IO.IOException($"再照合中にファイルを確認できませんでした - {update.FilePath}");
                }
            }
            if (crawlResult.UpdateFailed != 0)
                throw new System.IO.IOException($"再照合中に文書の登録に失敗しました - {root}");

            foreach (var path in crawlResult.FoundTargetFilePathSet)
            {
                cToken.ThrowIfCancellationRequested();
                records.Remove(Util.MakeDocumentFileKey(path));
            }

            var extensions = _app.GetExtractableExtNames();
            foreach (var pair in records)
            {
                cToken.ThrowIfCancellationRequested();
                var path = pair.Value.GetTextValue(Column.Documents.FILE_PATH);
                if (!pair.Key.StartsWith(prefix, StringComparison.Ordinal) || pair.Key != Util.MakeDocumentFileKey(path))
                    continue;

                var attributes = ReadAttributes(path);
                cToken.ThrowIfCancellationRequested();
                if (attributes == null)
                {
                    _app.GM.Delete(Table.Documents, key: pair.Key);
                    crawlResult.Deleted++;
                    InsertCoolTime(50);
                }
                else if (!attributes.Value.HasFlag(System.IO.FileAttributes.Directory)
                    && extensions.Contains(Path.GetExtension(path).TrimStart('.').ToLower())
                    && !ignore.Any(setting => setting.IsMatch(path, false)))
                {
                    // 列挙後に再作成された旧名は削除せず、同じサイズ・更新日時でも読み直す。
                    new DocumentFileUpdate(_app, true, path, new Dictionary<string, Groonga.RecordSet.Record>())
                        .Execute(workStack, crawlResult, cToken, progress);
                    if (crawlResult.UpdateFailed != 0 || !crawlResult.FoundTargetFilePathSet.Contains(path))
                        throw new System.IO.IOException($"再作成された文書を登録できませんでした - {path}");
                }
            }
        }

        private System.IO.FileAttributes? ReadAttributes(string path)
        {
            // Exists はアクセス拒否や切断でも false を返す。消失以外の例外は再試行へ回す。
            try
            {
                return File.GetAttributes(path);
            }
            catch (System.IO.FileNotFoundException) { }
            catch (System.IO.DirectoryNotFoundException) { }

            // 走査後に監視ルート自体が失われていないことも確認する。
            Directory.EnumerateFileSystemEntries(root).Any();
            return null;
        }
    }
}
