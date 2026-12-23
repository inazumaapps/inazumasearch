using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using InazumaSearch.Core;

namespace InazumaSearch.Groonga
{
    public partial class Manager
    {
        private void ReleaseGuard()
        {
            if (guardPath == null) return;
            File.Delete(guardPath);
            guardPath = null;
        }

        // 新しいDBを開いて設定を保存するまで、元のDB一式と確認ファイルを保持する。
        internal void MoveDatabaseTo(Manager destination, Action commit, IProgress<ProgressGuageState> progress)
        {
            lock (Locker)
            {
                EnsureAvailable();
                progress?.Report(new ProgressGuageState { Indeterminate = true });
                if (File.Exists(destination.DBPath) || Directory.EnumerateFiles(destination.DBDirPath)
                    .Any(path => DatabaseFileName.IsMatch(Path.GetFileName(path))))
                    throw new IOException("移動先に同名のファイルがあります。");

                var schema = GetSchemaVersion();
                var count = DocumentCountForMove();
                var copies = new List<string>();
                List<string> files;
                destination.AcquireGuard();
                try
                {
                    Shutdown(keepGuard: true);
                    try
                    {
                        files = GetDBFiles();
                        if (!files.Contains(DBPath, StringComparer.OrdinalIgnoreCase))
                            throw new InvalidDataException("元のDBの形式を確認できません。");

                        CopyDatabaseFiles(files, destination.DBDirPath, copies, progress);
                        destination.Boot(useMoveGuard: true);
                        if (destination.GetSchemaVersion() != schema || destination.DocumentCountForMove() != count)
                            throw new InvalidDataException("移動先のDBの内容が一致しません。");
                        commit();
                    }
                    catch
                    {
                        // 設定が切り替わっていない。新しいDBの障害を元のDBには引き継がない。
                        Boot(useMoveGuard: true);
                        throw;
                    }
                }
                catch
                {
                    destination.DiscardMoveCopies(copies);
                    throw;
                }

                // ここからは新しいDBが正。削除中断時は旧側に確認ファイルを残す。
                foreach (var path in files.Where(path => !string.Equals(path, DBPath, StringComparison.OrdinalIgnoreCase)))
                    File.Delete(path);
                File.Delete(DBPath);
                ReleaseGuard();
            }
        }

        private long DocumentCountForMove()
        {
            return Select(Table.Documents, outputColumns: new[] { VColumn.ID }, limit: 0).SearchResult.NHits;
        }

        private static void CopyDatabaseFiles(List<string> files, string directory, List<string> copies,
            IProgress<ProgressGuageState> progress)
        {
            var total = files.Sum(path => new FileInfo(path).Length);
            long copied = 0;
            foreach (var path in files)
            {
                var target = Path.Combine(directory, Path.GetFileName(path));
                using (var source = File.OpenRead(path))
                using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    copies.Add(target);
                    source.CopyTo(output);
                    output.Flush(true);
                    if (source.Length != output.Length) throw new IOException("ファイルのコピーが不完全です。");
                    copied += output.Length;
                }
                progress?.Report(new ProgressGuageState { Value = (int)(1000L * copied / total) });
            }
        }

        private void DiscardMoveCopies(List<string> copies)
        {
            if (Booting || Proc != null) Shutdown(keepGuard: true);
            if (RecoveryRequired) return;
            foreach (var path in copies) File.Delete(path);
            ReleaseGuard();
        }
    }
}
