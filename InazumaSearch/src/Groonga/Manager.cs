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
        public void Boot()
        {
            lock (Locker)
            {
                if (Booting || Proc != null) throw new InvalidOperationException("Groongaは既に起動しています。");
                if (RecoveryRequired) throw new GroongaFailure(FailureKind.PendingReview);
                try
                {
                    // 障害発生後のディスク書き込みに頼らない。異常終了・競合時も再オープンしない。
                    System.IO.Directory.CreateDirectory(DBDirPath);
                    AcquireGuard();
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
                    if (!RecoveryRequired) RecordFailure(failure, "boot", true);
                    throw;
                }
                catch (Exception ex) when (IsProcessError(ex))
                {
                    var failure = new GroongaFailure(FailureKind.Start);
                    RecordFailure(failure, "boot", true);
                    throw failure;
                }
            }
        }

        internal const string ReviewFileName = ".inazuma-review";
        private string guardPath;

        private void AcquireGuard()
        {
            var path = Path.Combine(DBDirPath, ReviewFileName);
            try
            {
                using (var stream = new System.IO.FileStream(path, System.IO.FileMode.CreateNew,
                    System.IO.FileAccess.Write, System.IO.FileShare.None))
                {
                    stream.WriteByte(1);
                    stream.Flush(true);
                }
                guardPath = path;
            }
            catch (System.IO.IOException)
            {
                if (System.IO.File.Exists(path)) throw new GroongaFailure(FailureKind.PendingReview);
                throw;
            }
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
                // UseShellExecute=false。CreateProcess が拒否された場合だけ今回の確認ファイルを解放する。
                Proc.Dispose();
                Proc = null;
                System.IO.File.Delete(guardPath);
                guardPath = null;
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

        public void Shutdown()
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
                    if (error == null && !RecoveryRequired && guardPath != null)
                    {
                        System.IO.File.Delete(guardPath);
                        guardPath = null;
                    }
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
            finally { Monitor.Exit(Locker); }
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

        /// <summary>
        /// データベースファイルの一覧を取得
        /// </summary>
        /// <returns></returns>
        public virtual List<string> GetDBFiles()
        {
            if (Directory.Exists(DBDirPath))
            {
                return Directory.GetFiles(DBDirPath)
                                .Where(p => Path.GetFileName(p).StartsWith(DB_NAME))
                                .ToList();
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
