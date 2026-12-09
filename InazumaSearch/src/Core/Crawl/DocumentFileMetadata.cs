using System;
using System.IO;

namespace InazumaSearch.Core.Crawl
{
    /// <summary>存在確認後に消失したファイルを、安全にスキップするための情報取得。</summary>
    internal static class DocumentFileMetadata
    {
        internal static bool TryRead(Func<long> readLength, Func<DateTime> readUpdated,
            Action<Exception> warn, out long length, out DateTime updated)
        {
            length = 0;
            updated = DateTime.MinValue;
            try
            {
                length = readLength();
                try
                {
                    updated = readUpdated();
                }
                catch (ArgumentOutOfRangeException ex)
                {
                    // 不正な更新日時には従来どおり仮の日付を使用する。
                    warn(ex);
                }
                return true;
            }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }
    }
}
