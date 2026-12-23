using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Text.RegularExpressions;
using InazumaSearch.Groonga.Exceptions;
using Alphaleonis.Win32.Filesystem;
using InazumaSearch.Core;

namespace InazumaSearch.Groonga
{
    public partial class Manager
    {
        /// <summary>
        /// DB名
        /// </summary>
        /// <remarks>
        /// 原則変更しないようにしてください。この値が変わると、以前のデータベースを引き継ぐことができません。
        /// </remarks>
        public const string DB_NAME = "InazumaSearch.db";
        /// <summary>
        /// ログ出力用オブジェクト
        /// </summary>
        public NLog.Logger Logger { get; protected set; }

        /// <summary>
        /// 起動中フラグ
        /// </summary>
        public bool Booting { get { return booting; } protected set { booting = value; } }
        private volatile bool booting;

        /// <summary>
        /// Groonga.exeのパス
        /// </summary>
        public virtual string GroongaExePath { get { return Path.Combine(System.Windows.Forms.Application.StartupPath, $"externals/{ApplicationEnvironment.GetPlatform()}/groonga/bin/groonga.exe"); } }

        /// <summary>
        /// Groonga.exeが存在するディレクトリのパス
        /// </summary>
        public string GroongaDirPath { get { return Path.GetDirectoryName(GroongaExePath); } }

        public string LogDirPath { get; protected set; }
        public string DBDirPath { get; set; }
        public string DBPath { get { return Path.Combine(DBDirPath, DB_NAME); } }

        /// <summary>
        /// デバッグ起動フラグ（通常はアプリケーションの値を引き継ぐ）
        /// </summary>
        public bool DebugMode { get; protected set; }

        public Process Proc { get; protected set; }

        /// <summary>
        /// コンストラクタ
        /// </summary>
        /// <param name="dbDirPath">DBディレクトリパス</param>
        /// <param name="logDirPath">ログディレクトリパス</param>
        /// <param name="debugMode">デバッグ起動フラグ（通常はアプリケーションの値を引き継ぐ）</param>
        public Manager(string dbDirPath, string logDirPath, bool debugMode)
        {
            Booting = false;

            DBDirPath = dbDirPath;
            LogDirPath = logDirPath;
            DebugMode = debugMode;

            Logger = NLog.LogManager.GetLogger(Core.LoggerName.Groonga);
        }

        /// <summary>
        /// Managerの起動 (Groongaの子プロセスを立ち上げる)
        /// </summary>
        public void Boot() => Boot(false);

        private void Boot(bool useMoveGuard)
        {
            lock (Locker)
            {
                if (Booting || Proc != null) throw new InvalidOperationException("Groongaは既に起動しています。");
                if (RecoveryRequired) throw new GroongaFailure(FailureKind.PendingReview);
                try
                {
                    // 前回の終了状態は起動条件にせず、現在の使用だけを排他制御する。
                    System.IO.Directory.CreateDirectory(DBDirPath);
                    if (useMoveGuard)
                    {
                        if (guard == null || !System.IO.File.Exists(DBPath))
                            throw new System.IO.IOException("移動中のデータベースを確認できません。");
                    }
                    else AcquireGuard();
                    version = "unknown";
                    stderrLines = 0;
                    StartProcess();
                    Booting = true;
                    var status = ExecuteCommand("status") as Newtonsoft.Json.Linq.JObject;
                    var token = status?["version"];
                    var value = token?.Type == Newtonsoft.Json.Linq.JTokenType.String ? (string)token : null;
                    version = value != null && Regex.IsMatch(value, @"\A[0-9]{1,3}(\.[0-9]{1,3}){1,3}\z") ? value : "unknown";
                }
                catch (GroongaFailure failure)
                {
                    if (Proc == null) ReleaseGuard();
                    if (!RecoveryRequired) RecordFailure(failure, "boot", true);
                    throw;
                }
                catch (Exception ex) when (IsProcessError(ex))
                {
                    if (Proc == null) ReleaseGuard();
                    var failure = new GroongaFailure(FailureKind.Start);
                    RecordFailure(failure, "boot", true);
                    throw failure;
                }
            }
        }

        private System.IO.FileStream guard;

        /// <summary>プロセス終了時にOSが解放するロック。ファイルの有無や内容は判定に使わない。</summary>
        private void AcquireGuard()
        {
            try
            {
                guard = new System.IO.FileStream(Path.Combine(DBDirPath, ".inazuma-lock"),
                    System.IO.FileMode.OpenOrCreate, System.IO.FileAccess.ReadWrite, System.IO.FileShare.None,
                    1, System.IO.FileOptions.DeleteOnClose);

                // 旧版や外部で起動したGroongaはこのロックを持たない。使用中のDB本体への書き込みも避ける。
                if (System.IO.File.Exists(DBPath))
                {
                    using (System.IO.File.Open(DBPath, System.IO.FileMode.Open, System.IO.FileAccess.Read,
                        System.IO.FileShare.Read)) { }
                }
            }
            catch (System.IO.IOException ex) when ((ex.HResult & 0xffff) == 32 || (ex.HResult & 0xffff) == 33)
            {
                ReleaseGuard();
                throw new GroongaFailure(FailureKind.DatabaseInUse);
            }
            catch
            {
                ReleaseGuard();
                throw;
            }
        }

        private void ReleaseGuard()
        {
            guard?.Dispose();
            guard = null;
        }

        private static bool IsProcessError(Exception ex)
        {
            return ex is System.IO.IOException || ex is UnauthorizedAccessException ||
                ex is InvalidOperationException || ex is System.ComponentModel.Win32Exception;
        }

        internal virtual void StartProcess()
        {
            // DBファイルがすでに存在しているかを調べる
            var newMode = !System.IO.File.Exists(DBPath);
            // ログフォルダが存在していなければログフォルダも作成
            System.IO.Directory.CreateDirectory(LogDirPath);

            Proc = new Process();

            Proc.StartInfo.FileName = GroongaExePath;
            var logPath = Path.Combine(LogDirPath, "groonga.log");
            var queryLogPath = Path.Combine(LogDirPath, "groonga_query.log");
            var debugOnlyOptions = (DebugMode ? $"--log-level debug --log-path \"{logPath}\" --query-log-path \"{queryLogPath}\" " : "");
            Proc.StartInfo.Arguments = $"{debugOnlyOptions} {(newMode ? "-n" : "")} \"{DBPath}\"";
            Proc.StartInfo.UseShellExecute = false;
            Proc.StartInfo.StandardOutputEncoding = Encoding.UTF8;
            Proc.StartInfo.StandardErrorEncoding = Encoding.UTF8;
            Proc.StartInfo.RedirectStandardOutput = true;
            Proc.StartInfo.RedirectStandardInput = true;
            Proc.StartInfo.RedirectStandardError = true;
            Proc.StartInfo.CreateNoWindow = true;

            Proc.ErrorDataReceived += Proc_ErrorDataReceived;
            try { StartChild(); }
            catch (System.ComponentModel.Win32Exception ex) when (StartFailure(ex.NativeErrorCode) != FailureKind.Start)
            {
                // CreateProcessが拒否された場合は、原因に応じたエラーを返す。
                Proc.Dispose();
                Proc = null;
                throw new GroongaFailure(StartFailure(ex.NativeErrorCode));
            }
            catch
            {
                Proc.Dispose();
                Proc = null;
                throw;
            }
            Proc.BeginErrorReadLine();
        }

        internal virtual void StartChild() { Proc.Start(); }

        private static FailureKind StartFailure(int code)
        {
            switch (code)
            {
                case 1260: // ERROR_ACCESS_DISABLED_BY_POLICY
                case 4551: // ERROR_SYSTEM_INTEGRITY_POLICY_VIOLATION
                    return FailureKind.PolicyBlocked;
                case 2:
                case 3:
                    return FailureKind.MissingExecutable;
                case 5:
                    return FailureKind.AccessDenied;
                default:
                    return FailureKind.Start;
            }
        }

        internal virtual bool Exited { get { return Proc.HasExited; } }

        internal virtual bool FinishProcess()
        {
            if (!Proc.HasExited && RecoveryRequired)
            {
                // 壊れたパイプにはquitを送らない。書き込み中のCloseも呼び出し元を待たせない。
                var child = Proc;
                System.Threading.Tasks.Task.Run(() =>
                {
                    try { child.StandardInput.Close(); }
                    catch (Exception ex) when (IsProcessError(ex)) { }
                });
            }
            if (!Proc.WaitForExit(10000)) return false;
            if (Proc.ExitCode != 0 && !RecoveryRequired)
                RecordFailure(new GroongaFailure(FailureKind.Exit), "shutdown", true);
            var success = Proc.ExitCode == 0;
            Proc.Dispose();
            Proc = null;
            return success;
        }

        public void Shutdown() => Shutdown(false);

        private void Shutdown(bool keepGuard)
        {
            if (!Monitor.TryEnter(Locker, 15000)) throw new GroongaFailure(FailureKind.Timeout);
            try
            {
                if (!Booting && Proc == null) return;
                GroongaFailure error = null;
                try
                {
                    if (!RecoveryRequired)
                    {
                        if (Exited) throw new GroongaFailure(FailureKind.Exit);
                        var result = ExecuteCommand("quit");
                        if (result.Type != Newtonsoft.Json.Linq.JTokenType.Boolean || !(bool)result)
                            throw new GroongaFailure(FailureKind.Exit);
                    }
                }
                catch (GroongaFailure failure)
                {
                    error = failure;
                    if (!RecoveryRequired) RecordFailure(failure, "quit", true);
                }
                catch (Exception ex) when (IsProcessError(ex))
                {
                    error = new GroongaFailure(FailureKind.Exit);
                    RecordFailure(error, "quit", true);
                }
                Booting = false;
                try
                {
                    if (!FinishProcess()) error = error ?? new GroongaFailure(FailureKind.Exit);
                }
                catch (Exception ex) when (IsProcessError(ex))
                {
                    error = error ?? new GroongaFailure(FailureKind.Exit);
                }
                if (error != null)
                {
                    if (!RecoveryRequired) RecordFailure(error, "shutdown", true);
                    throw error;
                }
                if (RecoveryRequired) throw new GroongaFailure(FailureKind.PendingReview);
            }
            finally
            {
                try { if (Proc == null && !keepGuard) ReleaseGuard(); }
                finally { Monitor.Exit(Locker); }
            }
        }

        public void Reboot()
        {
            lock (Locker)
            {
                EnsureAvailable();
                Shutdown();
                Boot();
            }
        }

        internal void CloseOnExit()
        {
            try { Shutdown(); }
            catch (GroongaFailure ex) { LogDiagnostic(ex.Message, true); }
        }

        private void Proc_ErrorDataReceived(object sender, DataReceivedEventArgs e)
        {
            if (e.Data != null && ReferenceEquals(sender, Proc) && Interlocked.Increment(ref stderrLines) == 1)
                LogDiagnostic("Groonga stderr received (content omitted)");
        }

        // Groonga の本体、設定、オブジェクト、索引チャンクと分割ファイルに限定する。
        private static readonly Regex DatabaseFileName = new Regex(
            @"\A" + Regex.Escape(DB_NAME) + @"(?:\.(?:conf|options|[0-9a-f]{7}(?:\.c)?))?(?:\.[0-9a-f]{3})?\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // .conf や数字だけの拡張子は利用者のファイルにもあり得る。分割ファイルは直前の
        // 部分と本体が揃っている場合に限り、本体の Groonga ヘッダーで判定する。
        private static bool IsDatabaseFile(string path)
        {
            var name = Path.GetFileName(path);
            var ext = Path.GetExtension(name);
            if (ext.Length == 4)
            {
                int part = Convert.ToInt32(ext.Substring(1), 16);
                if (part == 0) return false;
                var parent = path.Substring(0, path.Length - ext.Length);
                var previous = part == 1 ? parent : parent + "." + (part - 1).ToString("X3");
                if (!System.IO.File.Exists(previous)) return false;
                // Groonga の 1 GiB 分割以外では、ダブル配列辞書の先頭にファイルサイズが入る。
                if (new System.IO.FileInfo(previous).Length < (1L << 30))
                {
                    using (var reader = new System.IO.BinaryReader(System.IO.File.OpenRead(path)))
                    {
                        if (reader.BaseStream.Length < sizeof(long) || reader.ReadInt64() != reader.BaseStream.Length)
                            return false;
                    }
                }
                path = parent;
            }
            if (!System.IO.File.Exists(path)) return false;
            using (var stream = System.IO.File.OpenRead(path))
            {
                var header = new byte[11];
                return stream.Read(header, 0, header.Length) == header.Length &&
                    Encoding.ASCII.GetString(header) == "GROONGA:IO:";
            }
        }

        internal void ClearDatabaseFiles()
        {
            lock (Locker)
            {
                if (Booting || RecoveryRequired) throw new InvalidOperationException("データベースを初期化できません。");
                if (!System.IO.File.Exists(DBPath)) return;
                // Shutdown後に他プロセスが開いた場合も破棄しない。
                AcquireGuard();
                try
                {
                    var files = GetDBFiles();
                    if (!files.Any(p => string.Equals(Path.GetFileName(p), DB_NAME, StringComparison.OrdinalIgnoreCase)))
                        throw new System.IO.InvalidDataException("データベースの形式を確認できません。");
                    foreach (var path in files.Where(p => !string.Equals(Path.GetFileName(p), DB_NAME, StringComparison.OrdinalIgnoreCase)))
                        System.IO.File.Delete(path);
                    System.IO.File.Delete(DBPath);
                }
                finally { ReleaseGuard(); }
            }
        }

        /// <summary>
        /// データベースファイルの一覧を取得
        /// </summary>
        /// <returns></returns>
        public virtual List<string> GetDBFiles()
        {
            if (System.IO.Directory.Exists(DBDirPath))
            {
                var paths = System.IO.Directory.GetFiles(DBDirPath).Where(p => DatabaseFileName.IsMatch(Path.GetFileName(p)));
                // 起動中はサイズ表示のみ。初期化・移動の前には停止済みのファイルを確認する。
                return (Booting ? paths : paths.Where(IsDatabaseFile)).ToList();
            }
            else
            {
                return new List<string>();
            }
        }

        /// <summary>
        /// データベースのファイルサイズ合計を取得
        /// </summary>
        /// <returns></returns>
        public virtual long GetDBFileSizeTotal()
        {
            long size = 0;
            foreach (var path in GetDBFiles())
            {
                size += new FileInfo(path).Length;
            }
            return size;
        }


    }
}
