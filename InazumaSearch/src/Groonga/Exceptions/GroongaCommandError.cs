using System;

namespace InazumaSearch.Groonga.Exceptions
{
    public enum FailureKind
    {
        Command, Corrupt, BodyDecompression, Compression, SharingViolation,
        Stopped, Start, PendingReview, Prepare, Send, Receive, EndOfStream, EmptyLine,
        InvalidJson, InvalidHeader, InvalidBody, UnexpectedCount, Timeout, Exit, InvalidDocuments, PolicyBlocked, MissingExecutable, AccessDenied, DatabaseInUse
    }

    // 例外は障害報告にも渡る。生の応答や入出力例外を保持しない。
    public class GroongaFailure : Exception
    {
        public FailureKind Kind { get; private set; }
        public string Diagnostic { get; internal set; }
        public override string Message { get { return base.Message + " (" + Kind + ") " + Diagnostic; } }

        // 想定外のリターンコードやプログラム例外は、既存の例外処理へ渡す。
        public bool IsExpected
        {
            get
            {
                if (Kind != FailureKind.Command) return true;
                var error = (GroongaCommandError)this;
                return error.ReturnCode == -1 || error.ReturnCode == CommandReturnCode.GRN_SYNTAX_ERROR ||
                    error.ReturnCode == CommandReturnCode.GRN_INVALID_ARGUMENT ||
                    error.ReturnCode == CommandReturnCode.GRN_NO_MEMORY_AVAILABLE;
            }
        }

        public string Guidance
        {
            get
            {
                const string protect = "更新を停止しました。アプリを終了し、DB一式と設定を退避してから、コピー上で状態を確認してください。";
                switch (Kind)
                {
                    case FailureKind.Corrupt:
                        return "Groonga がファイルの破損を報告しました（-53）。" + protect;
                    case FailureKind.BodyDecompression:
                        return "保存済みの文書本文を展開できません（-79）。" + protect;
                    case FailureKind.Compression:
                        return "圧縮データの処理に失敗しました（-79）。DBと設定を退避し、圧縮データの状態を確認してください。";
                    case FailureKind.SharingViolation:
                        return "Windows の共有違反です。DB保存先を使用中のプロセスを調べ、競合を解消してください。";
                    case FailureKind.DatabaseInUse:
                        return "検索データベースをほかのプロセスが使用しています。使用中のアプリを終了してから再試行してください。";
                    case FailureKind.PendingReview:
                        return "DBが使用中か、前回の処理結果が未確認です。他のGroongaが停止しているか確認してください。" + protect;
                    case FailureKind.Prepare:
                        return "送信前にデータの準備に失敗しました。入力内容と診断ログを確認してください。";
                    case FailureKind.Command:
                        var command = (GroongaCommandError)this;
                        if (command.ReturnCode == CommandReturnCode.GRN_NO_MEMORY_AVAILABLE)
                            return "Groonga のメモリが不足しました。空きメモリと更新結果を確認してください。";
                        return "Groonga がエラーを返しました。診断ログを確認してください。";
                    case FailureKind.Stopped:
                        return "検索DBが停止中です。DBの移動や更新が完了してから再度お試しください。";
                    case FailureKind.UnexpectedCount:
                        return "登録件数が一致せず、更新結果を確認できません。" + protect;
                    case FailureKind.InvalidDocuments:
                        return "文書一覧に重複または不整合が見つかりました。" + protect;
                    case FailureKind.PolicyBlocked:
                        return "Windows のアプリケーション制御により groonga.exe がブロックされました。配布元を確認し、管理者に実行ポリシーの確認を依頼してください。";
                    case FailureKind.MissingExecutable:
                        return "groonga.exe またはその保存先が見つかりません。インストール内容を確認してください。";
                    case FailureKind.AccessDenied:
                        return "groonga.exe を実行する権限がありません。管理者にアクセス権の確認を依頼してください。";
                    case FailureKind.Start:
                        return "検索DBを起動できません。保存先の権限と空き容量を確認してください。";
                    default:
                        return "検索DBから正常な応答を確認できません。" + protect;
                }
            }
        }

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
