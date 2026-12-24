using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Waypoint.Tests;

public class AccountStoreTests : IDisposable
{
    readonly string _temp = Path.Combine(Path.GetTempPath(), "waypoint-acct-tests-" + Guid.NewGuid().ToString("N"));

    public AccountStoreTests() => Directory.CreateDirectory(_temp);

    public void Dispose()
    {
        try { if (Directory.Exists(_temp)) Directory.Delete(_temp, recursive: true); }
        catch (IOException) { }
    }

    static SqliteConnection OpenRaw(string path)
    {
        var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        conn.Open();
        return conn;
    }

    static void Exec(SqliteConnection db, string sql, params (string Name, object Value)[] parameters)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in parameters) cmd.Parameters.AddWithValue(n, v);
        cmd.ExecuteNonQuery();
    }

    static object? Scalar(SqliteConnection db, string sql, params (string Name, object Value)[] parameters)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in parameters) cmd.Parameters.AddWithValue(n, v);
        return cmd.ExecuteScalar();
    }

    const string UpdatesDdl = "CREATE TABLE updates(name TEXT PRIMARY KEY,hash TEXT NOT NULL,state TEXT NOT NULL,applied_utc TEXT NOT NULL,speed_ms INTEGER NOT NULL) STRICT;";
    const string UpdatesVerifiedDdl = "CREATE TABLE updates_verified(name TEXT PRIMARY KEY,path TEXT NOT NULL,size INTEGER NOT NULL,mtime_ticks INTEGER NOT NULL,hash TEXT NOT NULL,verified_utc INTEGER NOT NULL) STRICT;";
    /// <summary>The table with one thing changed: a column more, a type, the key, a generated column more, a foreign key, a
    /// column generated, the order. None is the one Waypoint knows.</summary>
    static readonly string[] ChangedUpdatesVerified =
    [
        UpdatesVerifiedDdl.Replace(") STRICT", ",future TEXT) STRICT"),
        UpdatesVerifiedDdl.Replace("size INTEGER", "size TEXT"),
        UpdatesVerifiedDdl.Replace("name TEXT PRIMARY KEY,path TEXT NOT NULL", "name TEXT NOT NULL,path TEXT PRIMARY KEY"),
        UpdatesVerifiedDdl.Replace(") STRICT", ",g TEXT GENERATED ALWAYS AS (hash) VIRTUAL) STRICT"),
        UpdatesVerifiedDdl.Replace("path TEXT NOT NULL", "path TEXT NOT NULL REFERENCES updates(name)"),
        UpdatesVerifiedDdl.Replace("hash TEXT NOT NULL", "hash TEXT NOT NULL AS (path) STORED"),
        UpdatesVerifiedDdl.Replace("path TEXT NOT NULL,size INTEGER NOT NULL", "size INTEGER NOT NULL,path TEXT NOT NULL"),
    ];
    const string AuthDdl = UpdatesDdl + "CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;";
    const string SplitJsonCharactersDdl = UpdatesDdl + """
        CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;
        CREATE TABLE account_friends(owner TEXT NOT NULL,friend TEXT NOT NULL,PRIMARY KEY(owner,friend)) STRICT;
        CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;
        CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;
        CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;
        CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;
        CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;
        """;
    const string RelationalCharactersDdl = UpdatesDdl + """
        CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,class INTEGER NOT NULL,level INTEGER NOT NULL,league TEXT NOT NULL,area_id TEXT NOT NULL,created_utc TEXT NOT NULL,last_played_utc TEXT NOT NULL,last_town TEXT,portrait INTEGER NOT NULL DEFAULT 0,portrait_frame INTEGER NOT NULL DEFAULT 0,hardcore_death_league TEXT,hardcore_death_utc TEXT,hardcore_death_permanent INTEGER) STRICT;
        CREATE TABLE account_characters_json(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;
        CREATE TABLE account_friends(owner TEXT NOT NULL,friend TEXT NOT NULL,PRIMARY KEY(owner,friend),CHECK(owner<>friend)) STRICT;
        CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;
        CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;
        CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;
        CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;
        CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;
        CREATE TABLE character_saves(id INTEGER PRIMARY KEY,name TEXT NOT NULL COLLATE NOCASE,deleted_utc TEXT,has_inventories INTEGER NOT NULL DEFAULT 1,vitals_character TEXT,vitals_session TEXT,vitals_retired INTEGER,future_col TEXT) STRICT;
        CREATE UNIQUE INDEX character_saves_name ON character_saves(name) WHERE deleted_utc IS NULL;
        CREATE TABLE character_ascendancies(save INTEGER PRIMARY KEY REFERENCES character_saves(id),family TEXT NOT NULL,ascendancy TEXT NOT NULL,revision TEXT) STRICT;
        CREATE TABLE character_module_data(save INTEGER NOT NULL REFERENCES character_saves(id),key TEXT NOT NULL,value TEXT NOT NULL,PRIMARY KEY(save,key)) STRICT;
        CREATE TABLE stash_saves(id INTEGER PRIMARY KEY,account TEXT NOT NULL UNIQUE COLLATE NOCASE,last_tab INTEGER NOT NULL DEFAULT 0,next_item_id INTEGER NOT NULL DEFAULT 1,gold INTEGER NOT NULL DEFAULT 0) STRICT;
        CREATE TABLE stash_tab_headers(stash INTEGER NOT NULL REFERENCES stash_saves(id),tab INTEGER NOT NULL,name TEXT NOT NULL,hidden INTEGER NOT NULL DEFAULT 0,PRIMARY KEY(stash,tab)) STRICT;
        CREATE TABLE items(id INTEGER PRIMARY KEY,character INTEGER REFERENCES character_saves(id),stash INTEGER REFERENCES stash_saves(id),inventory INTEGER,role TEXT NOT NULL,parent INTEGER REFERENCES items(id),ord INTEGER NOT NULL,type INTEGER NOT NULL,CHECK((character IS NULL)<>(stash IS NULL))) STRICT;
        CREATE TABLE item_mods(item INTEGER NOT NULL REFERENCES items(id),ord INTEGER NOT NULL,mod TEXT NOT NULL,section INTEGER NOT NULL,stat_values TEXT NOT NULL,PRIMARY KEY(item,ord)) STRICT;
        CREATE TABLE item_skin_transfers(target INTEGER PRIMARY KEY REFERENCES items(id),source TEXT NOT NULL) STRICT;
        CREATE TABLE village_towns(account TEXT NOT NULL COLLATE NOCASE,league TEXT NOT NULL COLLATE NOCASE,treasury_gold INTEGER NOT NULL DEFAULT 0,PRIMARY KEY(account,league)) STRICT;
        CREATE TABLE village_reward_items(id INTEGER PRIMARY KEY AUTOINCREMENT,account TEXT NOT NULL COLLATE NOCASE,league TEXT NOT NULL COLLATE NOCASE,item_json TEXT NOT NULL) STRICT;
        """;

    static void WriteSourcePasswordContract(string root)
    {
        string path = Path.Combine(root, "src", "GameServer.Core", "Accounts", "AccountService.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path,
            "Pbkdf2(pw, Convert.FromBase64String(salt), 50_000, HashAlgorithmName.SHA256, 32)\n" +
            "SHA256.HashData(Encoding.Unicode.GetBytes(password))\nHash(Convert.ToHexString(digest), salt)");
    }

    static void WriteReleaseMarkers(string root)
    {
        File.WriteAllText(Path.Combine(root, LocalExileReleases.Launcher), "");
        File.WriteAllText(Path.Combine(root, LocalExileReleases.ManifestName), """{"version":"0.7.3-beta"}""");
    }

    [Fact]
    public void SaveBackup_copies_wal_pages_from_split_databases_into_standalone_files()
    {
        string srcDir = Path.Combine(_temp, "src #1");
        string dstDir = Path.Combine(_temp, "dst #1");
        Directory.CreateDirectory(srcDir);
        string chars = Path.Combine(srcDir, "characters.db");
        string auth = Path.Combine(srcDir, "auth.db");

        // Keep an open WAL writer with uncommitted checkpoint so data lives in the -wal file.
        using var cdb = OpenRaw(chars);
        Exec(cdb, "PRAGMA journal_mode=WAL; CREATE TABLE t(v TEXT); INSERT INTO t VALUES('from-wal-chars');");
        using var adb = OpenRaw(auth);
        Exec(adb, "PRAGMA journal_mode=WAL; CREATE TABLE a(v TEXT); INSERT INTO a VALUES('from-wal-auth');");

        string dstChars = Path.Combine(dstDir, "characters.db");
        string dstAuth = Path.Combine(dstDir, "auth.db");
        SqliteSaveBackup.Backup([(chars, dstChars), (auth, dstAuth)]);

        Assert.True(File.Exists(dstChars));
        Assert.True(File.Exists(dstAuth));
        Assert.False(File.Exists(dstChars + "-wal"));
        Assert.False(File.Exists(dstAuth + "-wal"));

        using (var verifyC = OpenRaw(dstChars))
        {
            Assert.Equal("from-wal-chars", Scalar(verifyC, "SELECT v FROM t"));
            Assert.Equal("delete", Scalar(verifyC, "PRAGMA journal_mode")?.ToString()?.ToLowerInvariant());
        }
        using (var verifyA = OpenRaw(dstAuth))
        {
            Assert.Equal("from-wal-auth", Scalar(verifyA, "SELECT v FROM a"));
            Assert.Equal("delete", Scalar(verifyA, "PRAGMA journal_mode")?.ToString()?.ToLowerInvariant());
        }

        // Refuses overwriting an existing backup destination.
        Assert.Throws<IOException>(() => SqliteSaveBackup.Backup([(chars, dstChars)]));
    }

    [Fact]
    public void CreateEmpty_creates_valid_empty_sqlite_file()
    {
        string empty = Path.Combine(_temp, "fresh", "characters.db");
        SqliteSaveBackup.CreateEmpty(empty);
        Assert.True(File.Exists(empty));
        using var db = OpenRaw(empty);
        Assert.Equal("ok", Scalar(db, "PRAGMA integrity_check"));
    }

    [Fact]
    public void Missing_database_allows_registration_without_creating_files()
    {
        string missing = Path.Combine(_temp, "no-saves", "characters.db");
        string missingAuth = Path.Combine(_temp, "no-saves", "auth.db");
        var catalog = AccountStore.Run(missing, _temp, new("List", "", ""), missingAuth);
        Assert.False(catalog.Exists);
        Assert.False(catalog.Writable);
        Assert.True(catalog.CanRegister);
        Assert.Empty(catalog.Accounts);
        Assert.False(File.Exists(missing));
        Assert.False(File.Exists(missingAuth));
    }

    [Fact]
    public void Relational_layout_with_scion_unlocked_and_release_install_supports_full_account_management()
    {
        string root = Path.Combine(_temp, "release #install");
        Directory.CreateDirectory(Path.Combine(root, "data"));
        WriteReleaseMarkers(root);

        string chars = Path.Combine(root, "data", "characters.db");
        string auth = Path.Combine(root, "data", "auth.db");
        string acctId = Guid.NewGuid().ToString("D");
        string otherId = Guid.NewGuid().ToString("D");
        string charId = Guid.NewGuid().ToString("D");

        using (var db = OpenRaw(auth))
        {
            Exec(db, AuthDdl);
            string acctJson = JsonSerializer.Serialize(new
            {
                Id = acctId,
                Name = "Alpha",
                PasswordHash = "private-hash",
                PasswordSalt = "private-salt",
                CreatedUtc = "2026-12-07T00:00:00Z",
                ClientDigestHash = "private-digest",
                ScionUnlocked = false,
            });
            string otherJson = JsonSerializer.Serialize(new
            {
                Id = otherId,
                Name = "Beta",
                PasswordHash = "h",
                PasswordSalt = "s",
                CreatedUtc = "2026-12-07T00:00:00Z",
                ClientDigestHash = (string?)null,
                ScionUnlocked = true,
            });
            Exec(db, "INSERT INTO accounts VALUES($id,$n,$a)", ("$id", acctId), ("$n", "Alpha"), ("$a", acctJson));
            Exec(db, "INSERT INTO accounts VALUES($id,$n,$a)", ("$id", otherId), ("$n", "Beta"), ("$a", otherJson));
        }
        using (var db = OpenRaw(chars))
        {
            Exec(db, RelationalCharactersDdl + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');");
            Exec(db, "INSERT INTO account_characters VALUES($id,$aid,'Hero',3,77,'Standard','1_1_1','2026-01-01T00:00:00Z','2026-01-02T00:00:00Z','1_1_town',0,2,NULL,NULL,NULL)",
                ("$id", charId), ("$aid", acctId));
            Exec(db, "INSERT INTO character_saves(name,deleted_utc,has_inventories,vitals_character,vitals_session,vitals_retired,future_col) VALUES('Hero',NULL,1,$vc,$vs,0,'keep-me')",
                ("$vc", charId), ("$vs", Guid.NewGuid().ToString("D")));
            long saveId = Convert.ToInt64(Scalar(db, "SELECT last_insert_rowid()"));
            Exec(db, "INSERT INTO character_ascendancies VALUES($s,'Normal','Witch3','3.29.3d')", ("$s", saveId));
            Exec(db, "INSERT INTO items(character,stash,inventory,role,parent,ord,type) VALUES($s,NULL,1,'placed',NULL,0,100)", ("$s", saveId));
            long bodyId = Convert.ToInt64(Scalar(db, "SELECT last_insert_rowid()"));
            Exec(db, "INSERT INTO items(character,stash,inventory,role,parent,ord,type) VALUES($s,NULL,1,'socketed',$p,0,200)", ("$s", saveId), ("$p", bodyId));
            Exec(db, "INSERT INTO item_mods VALUES($i,0,'ModA',0,'[1]')", ("$i", bodyId));
            Exec(db, "INSERT INTO item_skin_transfers VALUES($i,'{\"Type\":999}')", ("$i", bodyId));

            Exec(db, "INSERT INTO stash_saves(account,last_tab,next_item_id,gold) VALUES('Alpha',0,2,50)");
            long stashId = Convert.ToInt64(Scalar(db, "SELECT last_insert_rowid()"));
            Exec(db, "INSERT INTO stash_tab_headers VALUES($s,0,'Main',0),($s,1,'Hidden',1)", ("$s", stashId));
            Exec(db, "INSERT INTO village_towns VALUES('Alpha','Standard',500),('Beta','Standard',100)");
            Exec(db, "INSERT INTO village_reward_items(account,league,item_json) VALUES('Alpha','Standard','{\"Type\":1}')");
            Exec(db, "INSERT INTO account_friends VALUES($a,$b)", ("$a", acctId), ("$b", otherId));
        }
        using (var cdb = OpenRaw(Path.Combine(root, "data", "client.db")))
        {
            Exec(cdb, "CREATE TABLE Ascendancy(_row INTEGER PRIMARY KEY, Id TEXT, Name TEXT, LeagueName TEXT); INSERT INTO Ascendancy VALUES(0,'Witch3','Elementalist','Harbinger');");
        }

        // 1. Read-only List sees ScionUnlocked accounts as Writable and never exposes verifiers.
        byte[] beforeChars = File.ReadAllBytes(chars);
        byte[] beforeAuth = File.ReadAllBytes(auth);
        var list = AccountStore.Run(chars, root, new("List", "", ""), auth);
        Assert.Equal(beforeChars, File.ReadAllBytes(chars));
        Assert.Equal(beforeAuth, File.ReadAllBytes(auth));
        Assert.True(list.Exists);
        Assert.True(list.Writable, list.Notice);
        Assert.True(list.CanRegister);
        string dumped = JsonSerializer.Serialize(list);
        Assert.DoesNotContain("private-hash", dumped);
        Assert.DoesNotContain("private-salt", dumped);
        Assert.DoesNotContain("private-digest", dumped);

        var alpha = list.Accounts.Single(a => a.Id == acctId);
        Assert.Single(alpha.Characters);
        Assert.Equal("Elementalist", alpha.Characters[0].Ascendancy);
        Assert.Equal(1, alpha.StashTabs);

        // 2. Password change works on a release install (no src/AccountService.cs) and matches LocalExile's verifier contract.
        string newPw = "Тест 🔑 password";
        var afterPw = AccountStore.Run(chars, root, new("Password", acctId, alpha.Revision, Password: newPw), auth);
        using (var db = OpenRaw(auth))
        {
            string raw = Scalar(db, "SELECT account FROM accounts WHERE id=$id", ("$id", acctId))!.ToString()!;
            using var doc = JsonDocument.Parse(raw);
            byte[] salt = Convert.FromBase64String(doc.RootElement.GetProperty("PasswordSalt").GetString()!);
            string expectedHash = Convert.ToBase64String(Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(newPw), salt, 50_000, HashAlgorithmName.SHA256, 32));
            string digestHex = Convert.ToHexString(SHA256.HashData(Encoding.Unicode.GetBytes(newPw)));
            string expectedClient = Convert.ToBase64String(Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(digestHex), salt, 50_000, HashAlgorithmName.SHA256, 32));
            Assert.Equal(expectedHash, doc.RootElement.GetProperty("PasswordHash").GetString());
            Assert.Equal(expectedClient, doc.RootElement.GetProperty("ClientDigestHash").GetString());
            Assert.False(doc.RootElement.GetProperty("ScionUnlocked").GetBoolean());
        }

        // 3. Stale revision is rejected.
        Assert.Throws<AccountStoreException>(() =>
            AccountStore.Run(chars, root, new("Rename", acctId, alpha.Revision, Name: "Stale"), auth));

        // 4. Full Duplicate clones characters, nested socketed items, stash and village tables.
        alpha = afterPw.Accounts.Single(a => a.Id == acctId);
        var afterDup = AccountStore.Run(chars, root, new("Duplicate", acctId, alpha.Revision, Name: "Copy", Password: "new-password",
            IncludeCharacters: true, IncludeStash: true, CharacterNames: new() { [charId] = "CopiedHero" }), auth);
        var copy = afterDup.Accounts.Single(a => a.Name == "Copy");
        Assert.Single(copy.Characters);
        Assert.Equal("Elementalist", copy.Characters[0].Ascendancy);
        using (var db = OpenRaw(chars))
        {
            long copySave = Convert.ToInt64(Scalar(db, "SELECT id FROM character_saves WHERE name='CopiedHero' AND deleted_utc IS NULL"));
            Assert.Equal(DBNull.Value, Scalar(db, "SELECT vitals_character FROM character_saves WHERE id=$id", ("$id", copySave)));
            Assert.Equal("keep-me", Scalar(db, "SELECT future_col FROM character_saves WHERE id=$id", ("$id", copySave)));
            Assert.Equal(2L, Convert.ToInt64(Scalar(db, "SELECT count(*) FROM items WHERE character=$id", ("$id", copySave))));
            Assert.Equal(500L, Convert.ToInt64(Scalar(db, "SELECT treasury_gold FROM village_towns WHERE account='Copy'")));
            Assert.Equal(1L, Convert.ToInt64(Scalar(db, "SELECT count(*) FROM village_reward_items WHERE account='Copy'")));
        }

        // 5. Rename updates accounts, stashes and village tables (including case-only rename).
        alpha = afterDup.Accounts.Single(a => a.Id == acctId);
        var afterCase = AccountStore.Run(chars, root, new("Rename", acctId, alpha.Revision, Name: "aLPHA"), auth);
        alpha = afterCase.Accounts.Single(a => a.Id == acctId);
        var afterRename = AccountStore.Run(chars, root, new("Rename", acctId, alpha.Revision, Name: "Gamma"), auth);
        using (var db = OpenRaw(chars))
        {
            Assert.Equal(1L, Convert.ToInt64(Scalar(db, "SELECT count(*) FROM stash_saves WHERE account='Gamma'")));
            Assert.Equal(1L, Convert.ToInt64(Scalar(db, "SELECT count(*) FROM village_towns WHERE account='Gamma'")));
        }

        // 6. Delete archives character_saves and removes owned stashes, village rows and friends.
        var gamma = afterRename.Accounts.Single(a => a.Id == acctId);
        var afterDelete = AccountStore.Run(chars, root, new("Delete", acctId, gamma.Revision, Name: "Gamma"), auth);
        Assert.DoesNotContain(afterDelete.Accounts, a => a.Id == acctId);
        using (var db = OpenRaw(chars))
        {
            Assert.NotNull(Scalar(db, "SELECT deleted_utc FROM character_saves WHERE name='Hero'"));
            Assert.Equal(0L, Convert.ToInt64(Scalar(db, "SELECT count(*) FROM stash_saves WHERE account='Gamma'")));
            Assert.Equal(0L, Convert.ToInt64(Scalar(db, "SELECT count(*) FROM village_towns WHERE account='Gamma'")));
            Assert.Equal(0L, Convert.ToInt64(Scalar(db, "SELECT count(*) FROM account_friends")));
            Assert.Equal(1L, Convert.ToInt64(Scalar(db, "SELECT count(*) FROM village_towns WHERE account='Beta'")));
        }
    }

    [Fact]
    public void Source_checkout_still_verifies_password_contract_and_keeps_unfamiliar_tables_read_only()
    {
        string root = Path.Combine(_temp, "source");
        Directory.CreateDirectory(Path.Combine(root, "data"));
        File.WriteAllText(Path.Combine(root, "GameServer.slnx"), "");
        WriteSourcePasswordContract(root);

        string chars = Path.Combine(root, "data", "characters.db");
        string auth = Path.Combine(root, "data", "auth.db");
        string acctId = Guid.NewGuid().ToString("D");

        using (var db = OpenRaw(auth))
        {
            Exec(db, AuthDdl);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", acctId), ("$a", JsonSerializer.Serialize(new
            {
                Id = acctId, Name = "Alpha", PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z", ScionUnlocked = false,
            })));
        }
        using (var db = OpenRaw(chars))
        {
            Exec(db, RelationalCharactersDdl + "INSERT INTO meta VALUES('accounts_imported','fixture');");
        }

        // Unfamiliar password format on source checkout is refused.
        File.WriteAllText(Path.Combine(root, "src", "GameServer.Core", "Accounts", "AccountService.cs"), "new format");
        var list = AccountStore.Run(chars, root, new("List", "", ""), auth);
        Assert.True(list.Writable);
        Assert.Throws<AccountStoreException>(() =>
            AccountStore.Run(chars, root, new("Password", acctId, list.Accounts[0].Revision, Password: "password"), auth));

        // Unknown table in characters.db disables direct writes but preserves CanRegister.
        using (var db = OpenRaw(chars))
            Exec(db, "CREATE TABLE future_unknown(id INTEGER PRIMARY KEY)");
        var ro = AccountStore.Run(chars, root, new("List", "", ""), auth);
        Assert.False(ro.Writable);
        Assert.True(ro.CanRegister);

        // Unknown table in auth.db disables both direct writes and CanRegister.
        using (var db = OpenRaw(auth))
            Exec(db, "CREATE TABLE future_auth(id TEXT PRIMARY KEY)");
        var badAuth = AccountStore.Run(chars, root, new("List", "", ""), auth);
        Assert.False(badAuth.Writable);
        Assert.False(badAuth.CanRegister);
    }

    [Fact]
    public void Relational_layout_accepts_only_the_known_updates_verified_table()
    {
        string root = Path.Combine(_temp, "verified");
        Directory.CreateDirectory(Path.Combine(root, "data"));
        string chars = Path.Combine(root, "data", "characters.db");
        string auth = Path.Combine(root, "data", "auth.db");
        string acctId = Guid.NewGuid().ToString("D");
        AccountInventory List() => AccountStore.Run(chars, root, new("List", "", ""), auth);
        using (var db = OpenRaw(chars))
            Exec(db, RelationalCharactersDdl + UpdatesVerifiedDdl + "INSERT INTO meta VALUES('accounts_imported','fixture');");
        using (var db = OpenRaw(auth))
        {
            Exec(db, AuthDdl + UpdatesVerifiedDdl);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", acctId), ("$a", JsonSerializer.Serialize(new
            {
                Id = acctId, Name = "Alpha", PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z", ScionUnlocked = false,
            })));
        }

        // A change is allowed and leaves its rows alone.
        foreach (string path in new[] { chars, auth })
            using (var db = OpenRaw(path)) Exec(db, "INSERT INTO updates_verified VALUES('a.sql','sql/a.sql',1,2,'h',3)");
        var list = List();
        Assert.True(list.Writable, list.Notice);
        list = AccountStore.Run(chars, root, new("Rename", acctId, list.Accounts[0].Revision, Name: "Gamma"), auth);
        Assert.Equal("Gamma", Assert.Single(list.Accounts).Name);
        foreach (string path in new[] { chars, auth })
            using (var db = OpenRaw(path))
                Assert.Equal("a.sql|sql/a.sql|1|2|h|3", Scalar(db, "SELECT name||'|'||path||'|'||size||'|'||mtime_ticks||'|'||hash||'|'||verified_utc FROM updates_verified"));

        // Another shape is as unfamiliar as an unknown table; in auth.db it also stops registration, which writes there.
        foreach (string path in new[] { chars, auth })
        {
            foreach (string ddl in ChangedUpdatesVerified)
            {
                using (var db = OpenRaw(path)) Exec(db, "DROP TABLE updates_verified;" + ddl);
                var changed = List();
                Assert.False(changed.Writable, ddl);
                Assert.Equal(path == chars, changed.CanRegister);
            }
            using (var db = OpenRaw(path)) Exec(db, "DROP TABLE updates_verified;" + UpdatesVerifiedDdl);
        }
        Assert.True(List().Writable);

        // A view named like one of SQLite's own functions is only another unknown view: the accounts still load.
        using (var db = OpenRaw(chars)) Exec(db, "CREATE VIEW pragma_table_xinfo AS SELECT 1 a");
        var viewed = List();
        Assert.False(viewed.Writable);
        Assert.Equal("Gamma", Assert.Single(viewed.Accounts).Name);
        using (var db = OpenRaw(chars)) Exec(db, "DROP VIEW pragma_table_xinfo");

        // It does not stand in for a missing updates table.
        using (var db = OpenRaw(auth)) Exec(db, "DROP TABLE updates");
        var noUpdates = List();
        Assert.False(noUpdates.Writable);
        Assert.False(noUpdates.CanRegister);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Another_column_type_in_accounts_or_updates_of_auth_db_is_read_only(bool relational)
    {
        string root = Path.Combine(_temp, "auth-types");
        Directory.CreateDirectory(root);
        string chars = Path.Combine(root, "characters.db");
        string auth = Path.Combine(root, "auth.db");
        using (var db = OpenRaw(chars))
            Exec(db, (relational ? RelationalCharactersDdl : SplitJsonCharactersDdl) + "INSERT INTO meta VALUES('accounts_imported','fixture');");
        AccountInventory List(string ddl)
        {
            using (var db = OpenRaw(auth)) Exec(db, "DROP TABLE IF EXISTS accounts;DROP TABLE IF EXISTS updates;" + ddl);
            return AccountStore.Run(chars, root, new("List", "", ""), auth);
        }
        Assert.True(List(AuthDdl).Writable);
        foreach (string ddl in new[] { AuthDdl.Replace("account TEXT", "account ANY"), AuthDdl.Replace("speed_ms INTEGER", "speed_ms ANY") })
        {
            Assert.NotEqual(AuthDdl, ddl);
            var changed = List(ddl);
            Assert.False(changed.Writable, ddl);
            Assert.False(changed.CanRegister, ddl);
        }
    }

    [Theory]
    [InlineData(true, "auth.db", "accounts", "account")]
    [InlineData(false, "auth.db", "accounts", "account")]
    [InlineData(false, "characters.db", "characters", "save")]
    public void A_missing_account_or_character_column_is_not_supported(bool relational, string file, string table, string column)
    {
        string root = Path.Combine(_temp, "missing-column");
        Directory.CreateDirectory(root);
        string chars = Path.Combine(root, "characters.db");
        string auth = Path.Combine(root, "auth.db");
        using (var db = OpenRaw(chars)) Exec(db, relational ? RelationalCharactersDdl : SplitJsonCharactersDdl);
        using (var db = OpenRaw(auth)) Exec(db, AuthDdl);
        using (var db = OpenRaw(Path.Combine(root, file))) Exec(db, $"ALTER TABLE {table} RENAME COLUMN {column} TO other");
        var error = Assert.ThrowsAny<Exception>(() => AccountStore.Run(chars, root, new("List", "", ""), auth));
        Assert.Contains("layout is not supported", error.Message);
    }

    [Fact]
    public void Split_json_layout_accepts_only_the_known_updates_verified_table()
    {
        string root = Path.Combine(_temp, "split-json");
        Directory.CreateDirectory(Path.Combine(root, "data"));
        string chars = Path.Combine(root, "data", "characters.db");
        string auth = Path.Combine(root, "data", "auth.db");
        using (var db = OpenRaw(auth)) Exec(db, AuthDdl);
        using (var db = OpenRaw(chars))
            Exec(db, SplitJsonCharactersDdl + "INSERT INTO meta VALUES('accounts_imported','fixture');");
        AccountInventory List() => AccountStore.Run(chars, root, new("List", "", ""), auth);
        Assert.True(List().Writable);

        foreach (string path in new[] { auth, chars })
        {
            using (var db = OpenRaw(path)) Exec(db, UpdatesVerifiedDdl);
            var known = List();
            Assert.True(known.Writable, known.Notice);
            Assert.True(known.CanRegister);
        }
        // In auth.db another shape also stops registration, which writes there.
        foreach (string path in new[] { auth, chars })
        {
            foreach (string ddl in ChangedUpdatesVerified)
            {
                using (var db = OpenRaw(path)) Exec(db, "DROP TABLE updates_verified;" + ddl);
                var changed = List();
                Assert.False(changed.Writable, ddl);
                Assert.Equal(path == chars, changed.CanRegister);
            }
            using (var db = OpenRaw(path)) Exec(db, "DROP TABLE updates_verified;" + UpdatesVerifiedDdl);
        }
        Assert.True(List().Writable);
    }

    [Fact]
    public void Relational_single_database_accepts_only_the_known_updates_verified_table()
    {
        string root = Path.Combine(_temp, "single");
        Directory.CreateDirectory(root);
        string saves = Path.Combine(root, "saves.db");
        using (var db = OpenRaw(saves))
            Exec(db, RelationalCharactersDdl + AuthDdl[UpdatesDdl.Length..] + UpdatesVerifiedDdl + "INSERT INTO meta VALUES('accounts_imported','fixture');");
        var list = AccountStore.Run(saves, root, new("List", "", ""));
        Assert.True(list.Writable, list.Notice);
        foreach (string ddl in ChangedUpdatesVerified)
        {
            using (var db = OpenRaw(saves)) Exec(db, "DROP TABLE updates_verified;" + ddl);
            list = AccountStore.Run(saves, root, new("List", "", ""));
            Assert.False(list.Writable, ddl);
            Assert.False(list.CanRegister, ddl);
        }
    }

    [Fact]
    public void Legacy_single_file_saves_db_supports_list_rename_duplicate_and_delete()
    {
        string root = Path.Combine(_temp, "legacy");
        Directory.CreateDirectory(Path.Combine(root, "data", "tables"));
        WriteSourcePasswordContract(root);
        File.WriteAllText(Path.Combine(root, "data", "tables", "Ascendancy.json"),
            """[{"Id":"Witch3","Name":"Elementalist","LeagueName":"Harbinger"}]""");

        string dbPath = Path.Combine(root, "saves #legacy.db");
        string acctId = Guid.NewGuid().ToString("D");
        string charId = Guid.NewGuid().ToString("D");
        using (var db = OpenRaw(dbPath))
        {
            Exec(db, """
                CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT UNIQUE COLLATE NOCASE,account TEXT);
                CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT,name TEXT UNIQUE COLLATE NOCASE,created_utc TEXT,character TEXT);
                CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT);
                CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT);
                CREATE TABLE stash_tabs(account TEXT COLLATE NOCASE,tab INTEGER,items TEXT,PRIMARY KEY(account,tab));
                CREATE TABLE deleted_characters(name TEXT,deleted_utc TEXT,save TEXT);
                CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT);
                INSERT INTO meta VALUES('accounts_imported','fixture');
                """);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", acctId), ("$a", JsonSerializer.Serialize(new
            {
                Id = acctId, Name = "Alpha", PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z", ClientDigestHash = (string?)null,
            })));
            Exec(db, "INSERT INTO account_characters VALUES($id,$aid,'Hero','2026-01-01T00:00:00Z',$c)",
                ("$id", charId), ("$aid", acctId), ("$c", JsonSerializer.Serialize(new
                {
                    Id = charId, AccountId = acctId, Name = "Hero", Class = 3, Level = 55, League = "Standard",
                    AreaId = "1_1_1", CreatedUtc = "2026-01-01T00:00:00Z", LastPlayedUtc = "2026-01-02T00:00:00Z", HardcoreDeath = (object?)null,
                })));
            Exec(db, "INSERT INTO characters VALUES('Hero',$s)", ("$s", """{"MainAscendancy":{"Selection":{"Family":"Phrecia","Id":"Witch3"}},"VitalsOwner":{"CharacterId":"x"}}"""));
            Exec(db, "INSERT INTO stashes VALUES('Alpha','{\"Gold\":1}')");
            Exec(db, "INSERT INTO stash_tabs VALUES('Alpha',0,'[]')");
        }

        // Such a database never had updates_verified: there it is an unknown table.
        using (var db = OpenRaw(dbPath)) Exec(db, UpdatesVerifiedDdl);
        Assert.False(AccountStore.Run(dbPath, root, new("List", "", "")).Writable);
        using (var db = OpenRaw(dbPath)) Exec(db, "DROP TABLE updates_verified");

        var list = AccountStore.Run(dbPath, root, new("List", "", ""));
        Assert.True(list.Writable);
        Assert.Equal("Harbinger", list.Accounts[0].Characters[0].Ascendancy);

        var dup = AccountStore.Run(dbPath, root, new("Duplicate", acctId, list.Accounts[0].Revision, Name: "Copy", Password: "secret",
            IncludeCharacters: true, IncludeStash: true, CharacterNames: new() { [charId] = "CopiedHero" }));
        Assert.Equal(2, dup.Accounts.Length);

        var alpha = dup.Accounts.Single(a => a.Id == acctId);
        var del = AccountStore.Run(dbPath, root, new("Delete", acctId, alpha.Revision, Name: "Alpha"));
        Assert.Single(del.Accounts);
        using (var db = OpenRaw(dbPath))
            Assert.Equal("Hero", Scalar(db, "SELECT name FROM deleted_characters"));
    }
}
