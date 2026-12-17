using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using InazumaSearch.Groonga.Exceptions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace InazumaSearch.Groonga
{
    public partial class Manager
    {
        private volatile GroongaFailure firstFailure;
        private string version = "unknown";
        private int stderrLines;
        public bool RecoveryRequired { get { return firstFailure != null; } }

        internal void EnsureAvailable()
        {
            var failure = firstFailure;
            if (failure != null) throw new GroongaFailure(FailureKind.PendingReview) { Diagnostic = failure.Diagnostic };
            if (!Booting) throw new GroongaFailure(FailureKind.Stopped);
        }

        private void RecordFailure(GroongaFailure failure, string command, bool stop, int attempt = 1)
        {
            var error = failure as GroongaCommandError;
            var code = error == null ? "unknown" : error.ReturnCode.ToString();
            int? pid = null, exit = null;
            try
            {
                pid = Proc?.Id;
                if (Proc != null && Proc.HasExited) exit = Proc.ExitCode;
            }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
            // 名前は固定のコマンドだけ。デバッグ入力や任意の文字列を転記しない。
            if (!Regex.IsMatch(command, @"\A(?:load|delete|select|suggest|object_list|object_exist|status|quit|io_flush|truncate|table_create|table_copy|table_remove|table_rename|column_create|column_copy|column_remove|column_rename|plugin_register|plugin_unregister|boot|shutdown|dataset)\z"))
                command = "other";
            failure.Diagnostic = $"command={command} stage={failure.Kind} attempt={attempt} code={code} " +
                $"version={version} pid={pid} exit={exit} stderrLines={stderrLines} location={error?.HasLocation}";
            if (attempt == 2) failure.Diagnostic += " first=SharingViolation retry=failed";
            if (stop && firstFailure == null) firstFailure = failure;
            Logger.Warn(failure.Message);
        }

        // 送受信、解析、更新可否の決定を同じ排他区間に収める。
        private JToken RunCommand(string name, IDictionary<string, object> options, string input,
            out string response, int? expectedCount = null, string rawLine = null, bool retryReadOnly = false)
        {
            var line = rawLine ?? FormatCommand(name, options);
            if (line.IndexOfAny(new[] { '\r', '\n', '\0' }) >= 0)
            {
                var failure = new GroongaFailure(FailureKind.Send);
                RecordFailure(failure, name, false);
                throw failure;
            }

            lock (Locker)
            {
                EnsureAvailable();
                for (var attempt = 1; ; attempt++)
                {
                    try
                    {
                        EnsureConnected();
                        response = Exchange(line, input, TimeoutFor(name));
                        var body = Parse(response);
                        if (expectedCount.HasValue && (body.Type != JTokenType.Integer ||
                            !body.Equals(new JValue((long)expectedCount.Value))))
                            throw new GroongaFailure(FailureKind.UnexpectedCount);
                        if (name == "select") ValidateSelect(body, options);
                        if (name == "delete" && (body.Type != JTokenType.Boolean || !(bool)body))
                            throw new GroongaFailure(FailureKind.InvalidBody);
                        if (attempt == 2) Logger.Info("command=select retry=success first=SharingViolation");
                        return body;
                    }
                    catch (GroongaFailure failure)
                    {
                        // load は -35 でも適用前とは限らない。応答断時は読み取りでも接続を隔離する。
                        var stop = !(failure is GroongaCommandError) || name == "load" || name == "delete" ||
                            failure.Kind == FailureKind.Corrupt || failure.Kind == FailureKind.BodyDecompression;
                        RecordFailure(failure, name, stop, attempt);
                        if (stop || attempt != 1 || !retryReadOnly || name != "select" ||
                            failure.Kind != FailureKind.SharingViolation) throw;
                        // 同じ子の正常なエラー応答だけを対象にし、再送直前にも生存を確認する。
                        Thread.Sleep(100);
                    }
                }
            }
        }

        private void EnsureConnected()
        {
            try
            {
                if (!Exited) return;
            }
            catch (Exception ex) when (IsProcessError(ex)) { }
            throw new GroongaFailure(FailureKind.Exit);
        }

        internal virtual int TimeoutFor(string name)
        {
            // 索引の構築・切替・フラッシュには通常の検索向け上限を適用しない。
            if (name == "quit") return 10000;
            if (name == "load" || name == "delete") return 30 * 60 * 1000;
            if (name == "status") return 120000;
            if (name == "select" || name == "suggest") return 300000;
            return 24 * 60 * 60 * 1000;
        }

        internal virtual void WriteLine(string line)
        {
            var bytes = Encoding.UTF8.GetBytes(line + "\n");
            Proc.StandardInput.BaseStream.Write(bytes, 0, bytes.Length);
            Proc.StandardInput.BaseStream.Flush();
        }

        internal virtual string ReadLine() { return Proc.StandardOutput.ReadLine(); }

        private string Exchange(string line, string input, int timeout)
        {
            // 同期パイプは書き込みも待機し得る。タイムアウト後はこの子を再利用しない。
            var io = Task.Run(() =>
            {
                var stage = FailureKind.Send;
                try
                {
                    WriteLine(line);
                    if (input != null) WriteLine(input);
                    stage = FailureKind.Receive;
                    return ReadLine();
                }
                catch (Exception ex) when (ex is System.IO.IOException || ex is InvalidOperationException ||
                                           ex is System.ComponentModel.Win32Exception)
                {
                    throw new GroongaFailure(stage);
                }
            });
            try
            {
                if (io.Wait(timeout)) return io.Result;
            }
            catch (AggregateException)
            {
                return io.GetAwaiter().GetResult();
            }
            io.ContinueWith(t => { var ignored = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
            throw new GroongaFailure(FailureKind.Timeout);
        }

        private static bool IsNumber(JToken token)
        {
            return token.Type == JTokenType.Integer || token.Type == JTokenType.Float;
        }

        internal static JToken Parse(string line)
        {
            if (line == null) throw new GroongaFailure(FailureKind.EndOfStream);
            if (string.IsNullOrWhiteSpace(line)) throw new GroongaFailure(FailureKind.EmptyLine);
            JArray result;
            try { result = JToken.Parse(line) as JArray; }
            catch (JsonException) { throw new GroongaFailure(FailureKind.InvalidJson); }
            var header = result == null || result.Count == 0 ? null : result[0] as JArray;
            int code;
            if (header == null || header.Count < 3 || header[0].Type != JTokenType.Integer ||
                !int.TryParse(header[0].ToString(), out code) || !IsNumber(header[1]) || !IsNumber(header[2]))
                throw new GroongaFailure(FailureKind.InvalidHeader);
            if (code != 0)
            {
                if (header.Count < 4 || header[3].Type != JTokenType.String)
                    throw new GroongaFailure(FailureKind.InvalidHeader);
                throw new GroongaCommandError(code, (string)header[3]) { HasLocation = header.Count >= 5 };
            }
            if (result.Count < 2 || result[1].Type == JTokenType.Null)
                throw new GroongaFailure(FailureKind.InvalidBody);
            return result[1];
        }

        private static void ValidateSelect(JToken body, IDictionary<string, object> options)
        {
            var sets = body as JArray;
            object drilldown;
            var count = options != null && options.TryGetValue("drilldown", out drilldown) && drilldown != null
                ? drilldown.ToString().Split(',').Length : 0;
            if (sets == null || sets.Count < 1 + count) throw new GroongaFailure(FailureKind.InvalidBody);
            foreach (var set in sets)
            {
                if (!(set is JArray) || set.Count() < 2 || !(set[0] is JArray) || !set[0].Any() ||
                    set[0][0].Type != JTokenType.Integer || !(set[1] is JArray) ||
                    set[1].Any(c => !(c is JArray) || c.Count() < 2) ||
                    set.Skip(2).Any(row => !(row is JArray) || row.Count() != set[1].Count()))
                    throw new GroongaFailure(FailureKind.InvalidBody);
            }
        }
    }
}
