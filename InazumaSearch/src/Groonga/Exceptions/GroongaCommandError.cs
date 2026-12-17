using System;

namespace InazumaSearch.Groonga.Exceptions
{
    public enum FailureKind
    {
        Command, Corrupt, BodyDecompression, Compression, SharingViolation,
        Stopped, Start, PendingReview, Send, Receive, EndOfStream, EmptyLine,
        InvalidJson, InvalidHeader, InvalidBody, UnexpectedCount, Timeout, Exit
    }

    // 例外は障害報告にも渡る。生の応答や入出力例外を保持しない。
    public class GroongaFailure : Exception
    {
        public FailureKind Kind { get; private set; }
        public string Diagnostic { get; internal set; }
        public override string Message { get { return base.Message + " (" + Kind + ") " + Diagnostic; } }

        internal GroongaFailure(FailureKind kind)
            : base("検索データベースの処理に失敗しました。DBと設定を退避し、状態を確認してください。")
        {
            Kind = kind;
        }
    }

    public class GroongaCommandError : GroongaFailure
    {
        public int ReturnCode { get; private set; }
        public bool HasLocation { get; internal set; }

        public GroongaCommandError(int returnCode, string message) : base(Classify(returnCode, message ?? ""))
        {
            ReturnCode = returnCode;
        }

        private static FailureKind Classify(int code, string message)
        {
            if (code == CommandReturnCode.GRN_FILE_CORRUPT) return FailureKind.Corrupt;
            if (code == CommandReturnCode.GRN_ZSTD_ERROR)
            {
                if (message.Contains("Documents.body") &&
                    (message.IndexOf("decompress", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     message.IndexOf("uncompress", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     message.Contains("Src size is incorrect")))
                    return FailureKind.BodyDecompression;
                return FailureKind.Compression;
            }
            if (code == -1 && message.Contains("system error[32]")) return FailureKind.SharingViolation;
            return FailureKind.Command;
        }
    }
}
