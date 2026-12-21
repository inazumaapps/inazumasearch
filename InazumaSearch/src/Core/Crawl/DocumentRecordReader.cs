using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;

namespace InazumaSearch.Core.Crawl
{
    /// <summary>巨大な単一JSON応答を避け、ID順のページを辞書へ読み込む。</summary>
    internal static class DocumentRecordReader
    {
        internal const int PageSize = 1000;

        internal static IDictionary<string, Groonga.RecordSet.Record> Read(
            Func<string, int, IList<Groonga.RecordSet.Record>> selectPage,
            string filter, CancellationToken cancellationToken, Action coolDown, Groonga.Manager manager = null)
        {
            var records = new Dictionary<string, Groonga.RecordSet.Record>();
            long lastId = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var cursor = "_id > " + lastId.ToString(CultureInfo.InvariantCulture);
                var pageFilter = string.IsNullOrEmpty(filter) ? cursor : "(" + filter + ") && (" + cursor + ")";
                var page = selectPage(pageFilter, PageSize);
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var record in page)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string key;
                    long id;
                    if (!record.TryGetDocumentIdentity(out id, out key) || id <= lastId || records.ContainsKey(key))
                    {
                        manager?.RejectDocumentList();
                        throw new InvalidOperationException("登録済み文書の一覧に不整合があります。");
                    }
                    records.Add(key, record);
                    lastId = id;
                }
                var finished = page.Count < PageSize;
                page = null;
                if (finished) return records;
                coolDown();
            }
        }
    }
}
