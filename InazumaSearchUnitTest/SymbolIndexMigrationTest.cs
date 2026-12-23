using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using InazumaSearch.Core;
using InazumaSearch.Groonga;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace InazumaSearchUnitTest
{
    /// <summary>実際のGroongaを使った索引更新・中断復旧のテスト</summary>
    [TestClass]
    public class SymbolIndexMigrationTest
    {
        /// <summary>テストごとに隔離するDBディレクトリ</summary>
        private string _directory;

        /// <summary>同梱エンジンを直接起動するテスト用マネージャー</summary>
        private FixtureManager _manager;

        /// <summary>従来のバージョン4のDBと文書を作成する</summary>
        [TestInitialize]
        public void Initialize()
        {
            _directory = Path.Combine(Path.GetTempPath(), "InazumaSymbolIndexTest-" + Guid.NewGuid());
            Directory.CreateDirectory(_directory);
            _manager = new FixtureManager(_directory);
            _manager.Start();
            _manager.CreateSchemaV1();
            // サジェスト用外部ツールを必要としない、検索索引と文書データのフィクスチャ
            _manager.UpgradeSchemaTo(3);
            _manager.UpgradeSchemaTo(4);
            var records = new List<IDictionary<string, object>>();
            foreach (var symbol in new[] { "▽", "◎", "□" })
            {
                foreach (var prefix in new[] { "", "第1章（", "第1章（ " })
                {
                    records.Add(new Dictionary<string, object>
                    {
                        { "_key", symbol + prefix }, { "body", prefix + symbol + "業務概要）に記載の通り～" },
                        { "title", prefix + symbol + "業務概要" }, { "file_name", prefix + symbol + "業務概要.txt" },
                        { "file_path", "C:\\documents\\" + symbol + prefix + ".txt" },
                        { "folder_path", "C:\\documents\\" }, { "folder_labels", new[] { "▽" } }
                    });
                }
            }
            _manager.Load(records, Table.Documents);
        }

        /// <summary>プロセスを停止し、自分が作った一時DBだけを削除する</summary>
        [TestCleanup]
        public void Cleanup()
        {
            if (_manager != null && _manager.Booting)
            {
                if (_manager.RecoveryRequired) _manager.CloseOnExit();
                else _manager.Shutdown();
            }
            if (_directory != null && Directory.Exists(_directory)) Directory.Delete(_directory, true);
        }

        private sealed class FixtureApplication : Application
        {
            public override string UserSettingDirPath { get; }
            public override string ThumbnailDirPath => Path.Combine(UserSettingDirPath, "thumbnail");
            internal override Manager CreateManager(string directory) => new FixtureManager(directory);

            internal FixtureApplication(string directory)
            {
                UserSettingDirPath = directory;
            }
        }

        /// <summary>旧版の確認ファイルが残り、開くこともできない状態でも、検索と再起動を妨げない。</summary>
        [TestMethod]
        public void StartupIgnoresLockedLegacyReviewFile()
        {
            _manager.Shutdown();
            var app = new FixtureApplication(_directory);
            var store = UserSetting.Store.Setup(app.UserSettingPath);
            store.PlainData.SymbolIndexMigrationPrompted = true;
            store.PlainData.LastBootVersion = "1.4.4";
            store.SaveDocumentDBDirPath(_directory);
            var marker = Path.Combine(_directory, ".inazuma-review");
            File.WriteAllBytes(marker, new byte[] { 1 });
            using (File.Open(marker, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                try
                {
                    Assert.IsTrue(app.Boot());
                    Assert.AreEqual(9L, app.GM.Select(Table.Documents, limit: 0).SearchResult.NHits);
                    app.GM.Shutdown();
                    Assert.IsTrue(app.Boot());
                    Assert.AreEqual(9L, app.GM.Select(Table.Documents, limit: 0).SearchResult.NHits);
                }
                finally { app.GM?.CloseOnExit(); }
            }
            CollectionAssert.AreEqual(new byte[] { 1 }, File.ReadAllBytes(marker));
        }

        /// <summary>別のGroongaが使用中なら拒否し、解放された後は再試行できる。</summary>
        [TestMethod]
        public void StartupCanRetryAfterDatabaseIsReleased()
        {
            var next = new FixtureManager(_directory);
            try
            {
                var failure = Assert.ThrowsException<InazumaSearch.Groonga.Exceptions.GroongaFailure>(() => next.Boot());
                Assert.AreEqual(InazumaSearch.Groonga.Exceptions.FailureKind.DatabaseInUse, failure.Kind);
                Assert.IsNull(next.Proc);
            }
            finally { next.CloseOnExit(); }
            _manager.Shutdown();
            _manager.Boot();
            Assert.AreEqual(9L, _manager.Select(Table.Documents, limit: 0).SearchResult.NHits);
        }

        // 起動時に設定を読めても置換できない場合、正常なDBに確認ファイルを残さない。
        [TestMethod]
        public void FailedStartupSaveReleasesHealthyDatabase()
        {
            _manager.Shutdown();
            var app = new FixtureApplication(_directory);
            var store = UserSetting.Store.Setup(app.UserSettingPath);
            store.PlainData.SymbolIndexMigrationPrompted = true;
            store.PlainData.LastBootVersion = "1.4.3";
            store.SaveDocumentDBDirPath(_directory);
            var backup = app.UserSettingPath + ".bak";
            File.Move(backup, backup + ".previous");
            Directory.CreateDirectory(backup);
            try
            {
                try
                {
                    app.Boot();
                    Assert.Fail("バックアップを作成できない場合は起動を中止する必要があります。");
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
                Assert.IsFalse(app.GM.Booting);
                Assert.IsFalse(File.Exists(Path.Combine(_directory, ".inazuma-lock")));
                Directory.Delete(backup);
                Assert.IsTrue(app.Boot());
                Assert.AreEqual(9L, app.GM.Select(Table.Documents, limit: 0).SearchResult.NHits);
            }
            finally { app.GM?.CloseOnExit(); }
        }

        private sealed class InterruptCopy : IProgress<ProgressGuageState>
        {
            public void Report(ProgressGuageState state)
            {
                if (!state.Indeterminate) throw new IOException("コピー失敗");
            }
        }

        [DataTestMethod]
        [DataRow("collision")]
        [DataRow("copy")]
        [DataRow("settings")]
        [DataRow("success")]
        public void DatabaseMoveKeepsVerifiedDatabaseAndSettingsTogether(string scenario)
        {
            _manager.Shutdown();
            var app = new FixtureApplication(_directory);
            var store = UserSetting.Store.Setup(app.UserSettingPath);
            store.PlainData.SymbolIndexMigrationPrompted = true;
            store.PlainData.LastBootVersion = "1.4.3";
            store.SaveDocumentDBDirPath(_directory);
            var destination = Directory.CreateDirectory(Path.Combine(_directory, "new")).FullName;
            var unrelated = Path.Combine(destination, "personal.txt");
            File.WriteAllText(unrelated, "keep");
            var collision = Path.Combine(destination, Manager.DB_NAME + ".conf");
            try
            {
                Assert.IsTrue(app.Boot());
                if (scenario == "collision") File.WriteAllText(collision, "keep");
                if (scenario == "settings")
                {
                    File.Delete(app.UserSettingPath + ".bak");
                    Directory.CreateDirectory(app.UserSettingPath + ".bak");
                }
                string error;
                bool success = scenario == "success";
                Assert.AreEqual(success, app.ChangeDocumentDBDir(destination, out error,
                    scenario == "copy" ? new InterruptCopy() : null));
                Assert.AreEqual(success, error == null);
                var expected = success ? destination : _directory;
                Assert.AreEqual(expected, app.GM.DBDirPath);
                Assert.AreEqual(expected, app.UserSettings.DocumentDBDirPath);
                Assert.AreEqual(expected, UserSetting.Store.Setup(app.UserSettingPath).DocumentDBDirPath);
                Assert.AreEqual(9L, app.GM.Select(Table.Documents, limit: 0).SearchResult.NHits);
                Assert.AreEqual("keep", File.ReadAllText(unrelated));
                if (scenario == "collision") Assert.AreEqual("keep", File.ReadAllText(collision));
                Assert.AreEqual(!success, File.Exists(_manager.DBPath));
                Assert.AreEqual(success, File.Exists(Path.Combine(destination, Manager.DB_NAME)));
                if (!success) Assert.AreEqual(scenario == "collision" ? 2 : 1, Directory.GetFiles(destination).Length);
                app.GM.Shutdown();
                Assert.IsFalse(File.Exists(Path.Combine(destination, ".inazuma-lock")));
                Assert.IsFalse(File.Exists(Path.Combine(_directory, ".inazuma-lock")));
                app.GM.Boot();
                Assert.AreEqual(9L, app.GM.Select(Table.Documents, limit: 0).SearchResult.NHits);
            }
            finally { app.GM?.CloseOnExit(); }
        }

        [TestMethod]
        public void ManagedChildExitDoesNotBlockNextSession()
        {
            _manager.Shutdown();
            _manager.Boot();
            _manager.Proc.Kill();
            Assert.IsTrue(_manager.Proc.WaitForExit(10000));
            var failure = Assert.ThrowsException<InazumaSearch.Groonga.Exceptions.GroongaFailure>(
                () => _manager.Select(Table.Documents));
            Assert.AreEqual(InazumaSearch.Groonga.Exceptions.FailureKind.Exit, failure.Kind);
            StringAssert.Contains(failure.Diagnostic, "pid=" + _manager.Proc.Id);
            _manager.CloseOnExit();
            var next = new FixtureManager(_directory);
            try
            {
                next.Boot();
                Assert.AreEqual(9L, next.Select(Table.Documents, limit: 0).SearchResult.NHits);
            }
            finally { next.CloseOnExit(); }
        }

        [TestMethod]
        public void ManagedProcessRestartsWithConfirmedData()
        {
            _manager.Shutdown();
            _manager.Boot();
            Assert.ThrowsException<InvalidOperationException>(() => _manager.Boot());
            _manager.Load(new[] { new Dictionary<string, object> { { "_key", "persisted" }, { "body", "再起動" } } }, Table.Documents);
            _manager.Reboot();
            Assert.AreEqual(1L, Hits("再起動"));
            _manager.Shutdown();
            Assert.IsFalse(File.Exists(Path.Combine(_directory, ".inazuma-review")));
        }

        /// <summary>自動セットアップでは、同意が必要な更新を適用しない</summary>
        [TestMethod]
        public void SetupPreservesLegacyIndex()
        {
            bool reCrawlRequired;
            _manager.SetupSchema(4, out reCrawlRequired);
            Assert.AreEqual(4L, _manager.GetSchemaVersion());
            Assert.IsFalse(reCrawlRequired);
            Assert.AreEqual(2L, Hits("▽業務概要"));
        }

        /// <summary>再クロールせず全索引を更新し、文書情報とIDを保持する</summary>
        [TestMethod]
        public void MigrationPreservesDocumentsAndFixesSymbolSearch()
        {
            var before = _manager.Select(Table.Documents, limit: -1, sortKeys: new[] { "_id" }).SearchResult;
            _manager.MigrateSymbolIndex();
            Assert.AreEqual(5L, _manager.GetSchemaVersion());
            foreach (var symbol in new[] { "▽", "◎", "□" })
            {
                foreach (var column in new[] { "body", "title", "file_name" })
                    Assert.AreEqual(3L, Hits(symbol + "業務概要", column));
            }
            var after = _manager.Select(Table.Documents, limit: -1, sortKeys: new[] { "_id" }).SearchResult;
            Assert.AreEqual(before.NHits, after.NHits);
            for (var i = 0; i < before.Records.Count; i++)
            {
                Assert.AreEqual(before.Records[i].Id, after.Records[i].Id);
                Assert.AreEqual(before.Records[i].Key, after.Records[i].Key);
                Assert.AreEqual(before.Records[i].GetTextValue("body"), after.Records[i].GetTextValue("body"));
            }
            Assert.AreEqual(9L, _manager.Select(Table.Documents, filter: "folder_path == \"C:\\\\documents\\\\\"", limit: 0).SearchResult.NHits);
            Assert.AreEqual(9L, _manager.Select(Table.Documents, filter: "folder_labels @ \"▽\"", limit: 0).SearchResult.NHits);
            Assert.IsFalse(_manager.ObjectExist(Manager.SymbolIndexBackup));
            Assert.IsFalse(_manager.ObjectExist(Manager.SymbolIndexBuilding));
            _manager.MigrateSymbolIndex();
            Assert.AreEqual(9L, _manager.Select(Table.Documents, limit: 0).SearchResult.NHits);
        }

        /// <summary>空DBでも更新できる</summary>
        [TestMethod]
        public void EmptyDatabaseCanMigrate()
        {
            _manager.Truncate(Table.Documents);
            _manager.MigrateSymbolIndex();
            Assert.AreEqual(5L, _manager.GetSchemaVersion());
            Assert.AreEqual(0L, _manager.Select(Table.Documents, limit: 0).SearchResult.NHits);
        }

        /// <summary>記号列の部分一致への変更と通常の日本語検索を確認する</summary>
        [TestMethod]
        public void SymbolSubstringSearchKeepsJapaneseSearch()
        {
            _manager.Load(new[]
            {
                new Dictionary<string, object> { { "_key", "cpp" }, { "body", "C++" } },
                new Dictionary<string, object> { { "_key", "cp" }, { "body", "C+" } },
                new Dictionary<string, object> { { "_key", "cs" }, { "body", "C#" } }
            }, Table.Documents);
            Assert.AreEqual(1L, Hits("\"C+\""));
            _manager.MigrateSymbolIndex();
            Assert.AreEqual(2L, Hits("\"C+\""));
            Assert.AreEqual(1L, Hits("\"C++\""));
            Assert.AreEqual(1L, Hits("\"C#\""));
            Assert.AreEqual(9L, Hits("業務概要"));
        }

        /// <summary>索引構築失敗時も旧索引を保持し、再試行できる</summary>
        [TestMethod]
        public void BuildFailureRestoresLegacyIndex()
        {
            _manager.ColumnRemove(Table.Documents, "title");
            Assert.ThrowsException<InvalidOperationException>(() => _manager.MigrateSymbolIndex());
            Assert.AreEqual(4L, _manager.GetSchemaVersion());
            Assert.AreEqual(2L, Hits("▽業務概要"));
            Assert.IsFalse(_manager.ObjectExist(Manager.SymbolIndexBuilding));
            _manager.ColumnCreate(Table.Documents, "title", new[] { ColumnCreateFlag.COLUMN_SCALAR }, DataType.Text);
            _manager.MigrateSymbolIndex();
            Assert.AreEqual(5L, _manager.GetSchemaVersion());
        }

        /// <summary>各切り替え段階でプロセスが終了しても、確定した構成へ復旧する</summary>
        [DataTestMethod]
        [DataRow(0)]
        [DataRow(1)]
        [DataRow(2)]
        [DataRow(3)]
        public void InterruptedSwitchRecovers(int stage)
        {
            _manager.TableCreate(Manager.SymbolIndexBuilding, flags: new[] { TableCreateFlag.TABLE_PAT_KEY },
                keyType: DataType.ShortText, defaultTokenizer: Tokenizer.TokenBigramSplitSymbol, normalizer: Normalizer.NormalizerAuto);
            _manager.ColumnCreate(Manager.SymbolIndexBuilding, "documents_body",
                new[] { ColumnCreateFlag.COLUMN_INDEX, ColumnCreateFlag.WITH_POSITION }, Table.Documents, "body");
            if (stage >= 1) _manager.TableRename(Table.DocumentsIndex, Manager.SymbolIndexBackup);
            if (stage >= 2) _manager.TableRename(Manager.SymbolIndexBuilding, Table.DocumentsIndex);
            if (stage >= 3) _manager.Load(new[] { new Dictionary<string, object> { { "_id", 1 }, { "schema_version", 5 } } }, Table.MetaData);
            _manager.ExecuteCommand("io_flush");
            _manager.Interrupt();
            _manager.Start();
            _manager.RecoverSymbolIndexMigration();
            Assert.AreEqual(stage == 3 ? 5L : 4L, _manager.GetSchemaVersion());
            Assert.AreEqual(stage == 3 ? 3L : 2L, Hits("▽業務概要"));
            Assert.AreEqual(9L, _manager.Select(Table.Documents, limit: 0).SearchResult.NHits);
            Assert.IsFalse(_manager.ObjectExist(Manager.SymbolIndexBackup));
            Assert.IsFalse(_manager.ObjectExist(Manager.SymbolIndexBuilding));
            _manager.RecoverSymbolIndexMigration();
        }

        /// <summary>指定した列への検索件数を取得する</summary>
        private long Hits(string query, string column = "body")
        {
            return _manager.Select(Table.Documents, query: query, matchColumns: new[] { column }, limit: 0).SearchResult.NHits;
        }

        /// <summary>テストホストの配置に依存せず、リポジトリ内のGroongaを利用する</summary>
        internal class FixtureManager : Manager
        {
            /// <summary>テスト用DBの保存先を設定する</summary>
            public FixtureManager(string directory) : base(directory, directory, false) { }

            public override string GroongaExePath
            {
                get
                {
                    var exe = Environment.GetEnvironmentVariable("INAZUMA_TEST_GROONGA");
                    if (!string.IsNullOrEmpty(exe)) return exe;
                    var root = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
                    while (root != null && !File.Exists(Path.Combine(root.FullName, "InazumaSearch.sln"))) root = root.Parent;
                    Assert.IsNotNull(root, "リポジトリ内でテストを実行してください。");
                    return Path.Combine(root.FullName, "InazumaSearch", "externals", ApplicationEnvironment.GetPlatform(), "groonga", "bin", "groonga.exe");
                }
            }

            // 旧版からの移行・中断を再現するため、旧版同様に確認ファイルを作らず開く。
            public void Start()
            {
                var exe = GroongaExePath;
                Proc = Process.Start(new ProcessStartInfo(exe, (File.Exists(DBPath) ? "" : "-n ") + "\"" + DBPath + "\"")
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                    RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8
                });
                Booting = true;
            }

            /// <summary>永続化後の強制終了を再現する</summary>
            public void Interrupt()
            {
                Proc.Kill();
                Assert.IsTrue(Proc.WaitForExit(10000));
                Proc.Dispose();
                Booting = false;
            }
        }

        [TestMethod]
        public void ResetPreservesUnrelatedFiles()
        {
            _manager.Shutdown();
            var keep = new[] { "personal.txt", Manager.DB_NAME + ".bak", Manager.DB_NAME + ".0000100.txt",
                Manager.DB_NAME + ".1234567", Manager.DB_NAME + ".abc", Manager.DB_NAME + ".002" };
            foreach (var name in keep) File.WriteAllText(Path.Combine(_directory, name), "keep");
            _manager.ClearDatabaseFiles();
            Assert.IsFalse(File.Exists(_manager.DBPath));
            foreach (var name in keep) Assert.AreEqual("keep", File.ReadAllText(Path.Combine(_directory, name)));
            Assert.AreEqual(keep.Length - 1, Directory.GetFiles(_directory, Manager.DB_NAME + "*").Length);
            _manager.Boot();
            _manager.CreateSchemaV1();
        }
    }
}
