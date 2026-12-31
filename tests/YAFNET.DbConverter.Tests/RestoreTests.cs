// Copyright (c) 2026-2027 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.Tests;

using System.IO.Compression;
using System.Text;

using Microsoft.Data.SqlClient;

using Xunit;

/// <summary>
/// Reads backup files.
/// </summary>
[Collection("Backup files")]
public sealed class RestoreTests : IDisposable
{
    private const string MySqlScript =
        """
        /*M!999999\- enable the sandbox mode */
        -- MySQL dump; with a comment 'that does not end
        /*!40101 SET @OLD_CHARACTER_SET_CLIENT=@@CHARACTER_SET_CLIENT */;
        /*!50503 SET NAMES utf8mb4 */;
        /*!40014 SET @OLD_FOREIGN_KEY_CHECKS=@@FOREIGN_KEY_CHECKS, FOREIGN_KEY_CHECKS=0 */;
        SET @@GLOBAL.GTID_PURGED=/*!80000 '+'*/ '';
        # another comment;
        CREATE DATABASE /*!32312 IF NOT EXISTS*/ `VICTIM` /*!40100 DEFAULT CHARACTER SET utf8mb4 */;
        USE `VICTIM`;
        DROP TABLE IF EXISTS `Items`;
        CREATE TABLE `Items` (
          `Id` int NOT NULL AUTO_INCREMENT, -- a comment; with a semicolon
          `Text` varchar(200) COLLATE utf8mb4_unicode_ci DEFAULT 'a;b',
          `Data` longblob,
          `Created` datetime DEFAULT NULL,
          PRIMARY KEY (`Id`)
        ) ENGINE=InnoDB AUTO_INCREMENT=8 DEFAULT CHARSET=utf8mb4;
        LOCK TABLES `Items` WRITE;
        /*!40000 ALTER TABLE `Items` DISABLE KEYS */;
        INSERT INTO `Items` VALUES (1,'it''s; \'ä\' \\',_binary 'BYTES','2026-01-02 03:04:05'),(2,"-- /* 漢 😀 # @x ? */",NULL,'0000-00-00 00:00:00');
        /*!40000 ALTER TABLE `Items` ENABLE KEYS */;
        UNLOCK TABLES;
        /*!50003 SET sql_mode = 'NO_AUTO_VALUE_ON_ZERO' */ ;
        DELIMITER ;;
        /*!50003 CREATE*/ /*!50017 DEFINER=`nobody`@`%`*/ /*!50003 TRIGGER `ItemsTrigger` BEFORE INSERT ON `Items` FOR EACH ROW BEGIN SET NEW.Text = 'x'; SET NEW.Data = NULL; END */;;
        DELIMITER ;
        /*!50001 CREATE VIEW `ItemsView` AS SELECT 1 AS `Id`*/;
        /*!50001 DROP VIEW IF EXISTS `ItemsView`*/;
        /*!50001 CREATE ALGORITHM=UNDEFINED */
        /*!50013 DEFINER=`nobody`@`%` SQL SECURITY DEFINER */
        /*!50001 VIEW `ItemsView` AS select `Items`.`Id` AS `Id` from `Items` */;
        GRANT ALL ON *.* TO `nobody`@`%`;
        INSERT INTO `Items` (`Text`) VALUES ('last')
        """;

    private const string PostgreSqlScript =
        """
        --
        -- PostgreSQL database dump; it's
        --
        \restrict abc
        SET statement_timeout = 0;
        SET a_setting_of_another_version = 0;
        SET client_encoding = 'UTF8';
        SET standard_conforming_strings = on;
        SELECT pg_catalog.set_config('search_path', '', false);
        DROP DATABASE "VICTIM";
        CREATE DATABASE "VICTIM" WITH TEMPLATE = template0 ENCODING = 'UTF8';
        ALTER DATABASE "VICTIM" OWNER TO nobody;
        \connect "VICTIM"
        SET client_encoding = 'UTF8';
        ALTER TABLE ONLY public."Items" DROP CONSTRAINT "Items_pkey";
        CREATE SCHEMA public;
        ALTER SCHEMA public OWNER TO nobody;
        CREATE FUNCTION public.stamp() RETURNS trigger LANGUAGE plpgsql AS $_$ BEGIN NEW."Text" := 'x;'; RETURN NEW; END; $_$;
        ALTER FUNCTION public.stamp() OWNER TO nobody;
        CREATE TABLE public."Items" (
            "Id" integer NOT NULL, /* a comment; /* in a comment */ ; */
            "Text" character varying(200) DEFAULT E'a;\'b'::character varying,
            "Data" bytea,
            "Created" timestamp without time zone
        );
        ALTER TABLE public."Items" OWNER TO nobody;
        CREATE SEQUENCE public."Items_Id_seq" AS integer START WITH 1 INCREMENT BY 1 NO MINVALUE NO MAXVALUE CACHE 1;
        ALTER SEQUENCE public."Items_Id_seq" OWNER TO nobody;
        ALTER SEQUENCE public."Items_Id_seq" OWNED BY public."Items"."Id";
        CREATE VIEW public."ItemsView" AS SELECT "Id" FROM public."Items";
        ALTER TABLE ONLY public."Items" ALTER COLUMN "Id" SET DEFAULT nextval('public."Items_Id_seq"'::regclass);
        COPY public."Items" ("Id", "Text", "Data", "Created") FROM stdin;
        1	it's; 'ä' \\	\\x00ff5c270a	2026-01-02 03:04:05
        2	-- /* 漢 😀 $1 */	\N	\N
        \.

        INSERT INTO public."Items" VALUES (3, 'last', NULL, NULL);
        SELECT pg_catalog.setval('public."Items_Id_seq"', 7, true);
        ALTER TABLE ONLY public."Items" ADD CONSTRAINT "Items_pkey" PRIMARY KEY ("Id");
        CREATE TRIGGER "ItemsTrigger" BEFORE INSERT ON public."Items" FOR EACH ROW EXECUTE FUNCTION public.stamp();
        GRANT ALL ON TABLE public."Items" TO nobody;
        \unrestrict abc
        """;

    private readonly string path = Path.Combine(Path.GetTempPath(), $"converter_{Guid.NewGuid():N}.sql");

    public static TheoryData<Server> ScriptServers => [Server.PostgreSql, Server.MySql, Server.MariaDb];

    public void Dispose()
    {
        File.Delete(this.path);
    }

    [Theory]
    [MemberData(nameof(ScriptServers))]
    public void A_script_of_the_converter_can_be_read(Server server)
    {
        using var source = BackupTests.CreateSource();
        using var result = new TestDatabase(Server.SqlServer);
        var type = GetScriptType(server);
        using (var from = source.Type.OpenSource(source.Location))
        using (var to = type.OpenDestination(this.path, ConversionMode.CreateTables))
        {
            DatabaseConverter.Convert(from, to, new ConversionOptions(ConversionMode.CreateTables), cancellationToken: TestContext.Current.CancellationToken);
        }

        Assert.Empty(this.Read(server, result).Warnings);

        Assert.Equal(source.Query(BackupTests.AllValues), result.Query(BackupTests.AllValues));
        result.Execute("INSERT INTO Items (Big) VALUES (77)");
        Assert.Equal("6", result.Query("SELECT Id FROM Items WHERE Big = 77"));
    }

    [Theory]
    [InlineData(Server.MySql, false)]
    [InlineData(Server.MariaDb, true)]
    public void A_script_of_mysqldump_can_be_read(Server server, bool isCompressed)
    {
        using var victim = new TestDatabase(server);
        using var result = new TestDatabase(Server.SqlServer);
        victim.Execute("CREATE TABLE \"Items\" (\"Id\" int)");

        // mysqldump does not escape the bytes of binary data.
        var parts = MySqlScript.Replace("VICTIM", victim.Name).Split("BYTES");
        byte[] script = [.. Encoding.UTF8.GetBytes(parts[0]), .. "\\0"u8, 0xFF, .. "\\\\\\'\\n''"u8, 0x80, .. "\\Z"u8, .. Encoding.UTF8.GetBytes(parts[1])];
        using (var file = File.Create(this.path))
        using (Stream stream = isCompressed ? new GZipStream(file, CompressionMode.Compress) : file)
        {
            stream.Write(script);
        }

        var warnings = this.Read(server, result).Warnings;

        Assert.Equal(["Trigger ItemsTrigger was not converted", "View ItemsView was not converted"], warnings.Order(StringComparer.Ordinal));
        AssertRows(result, "00FF5C270A27801A");
        Assert.Equal("0", victim.Query("SELECT count(*) FROM \"Items\""));
        Assert.Equal("1", victim.Query($"SELECT count(*) FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = '{victim.Name}'"));
        AssertNothingLeft(victim, server);
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void A_script_of_pg_dump_can_be_read(string lineBreak)
    {
        using var victim = new TestDatabase(Server.PostgreSql);
        using var result = new TestDatabase(Server.SqlServer);
        File.WriteAllText(this.path, PostgreSqlScript.Replace("VICTIM", victim.Name).ReplaceLineEndings(lineBreak));

        var warnings = this.Read(Server.PostgreSql, result).Warnings;

        Assert.Equal(
            ["Function stamp was not converted", "Trigger ItemsTrigger was not converted", "View ItemsView was not converted"],
            warnings.Order(StringComparer.Ordinal));
        AssertRows(result, "00FF5C270A");
        Assert.Equal("1", victim.Query("SELECT 1"));
        AssertNothingLeft(victim, Server.PostgreSql);
    }

    [Theory]
    [InlineData(Server.MySql, "USE a; CREATE TABLE t (i int); USE b;", "several databases: a, b")]
    [InlineData(Server.MySql, "CREATE TABLE a.t (i int);", "name of a database before")]
    [InlineData(Server.MySql, "CREATE TABLE t (i int); INSERT INTO `a` . `t` VALUES (1);", "name of a database before")]
    [InlineData(Server.MySql, "DROP TABLE t, a.t;", "not supported: DROP TABLE t, a.t")]
    [InlineData(Server.MySql, "CREATE TABLE t (i int); UPDATE t SET i = 1;", "not supported: UPDATE t")]
    [InlineData(Server.MySql, "/*!40101 SET NAMES latin1 */;", "character set latin1")]
    [InlineData(Server.MySql, "CREATE TABLE t (i nothing);", "can't be run on the server")]
    [InlineData(Server.MySql, "CREATE TABLE t (i int); INSERT INTO t VALUES ('1", "incomplete")]
    [InlineData(Server.PostgreSql, "\\connect a\n\\connect b\n", "several databases: a, b")]
    [InlineData(Server.PostgreSql, "SET client_encoding = 'LATIN1';", "encoding LATIN1")]
    [InlineData(Server.PostgreSql, "CREATE TABLE t (i int); DELETE FROM t;", "not supported: DELETE")]
    [InlineData(Server.PostgreSql, "CREATE TABLE t (i int); COPY t (i) FROM stdin;\n1\n", "incomplete")]
    [InlineData(Server.PostgreSql, "CREATE TABLE t (i int); COPY t (i) FROM stdin;\nx\n\\.\n", "can't be run on the server")]
    [InlineData(Server.PostgreSql, "PGDMP\x01", "pg_restore")]
    [InlineData(Server.PostgreSql, "COPY t (i) FROM '/etc/passwd';", "can't be run on the server")]
    [InlineData(Server.PostgreSql, "SET a = 1;", "no tables")]
    public void The_reason_is_shown_if_a_script_can_not_be_read(Server server, string script, string message)
    {
        using var result = new TestDatabase(Server.SqlServer);
        using var database = new TestDatabase(server);
        File.WriteAllText(this.path, script);

        var error = Assert.Throws<ConversionException>(() => this.Read(server, result));

        Assert.Contains(message, error.Message);
        AssertNothingLeft(database, server);
    }

    [Theory]
    [InlineData("utf-16", "UTF-16")]
    [InlineData("iso-8859-1", "not encoded as UTF-8")]
    public void A_script_must_be_utf8(string encoding, string message)
    {
        using var result = new TestDatabase(Server.SqlServer);
        File.WriteAllText(this.path, "CREATE TABLE ä (i int);", Encoding.GetEncoding(encoding));

        Assert.Contains(message, Assert.Throws<ConversionException>(() => this.Read(Server.MySql, result)).Message);
    }

    [Fact]
    public void The_newest_backup_of_a_sql_server_file_is_read()
    {
        using var source = BackupTests.CreateSource();
        using var result = new TestDatabase(Server.SqlServer);
        var file = $"{source.Name}.bak";
        source.Execute($"BACKUP DATABASE {source.Name} TO DISK = '{file}'");
        source.Execute($"UPDATE Items SET Text = N'newest' WHERE Id = 2; BACKUP DATABASE {source.Name} TO DISK = '{file}'");
        var expected = source.Query(BackupTests.AllValues);
        var backupPath = source.Query($"SELECT TOP 1 physical_device_name FROM msdb.dbo.backupmediafamily WHERE physical_device_name LIKE '%{file}'");
        try
        {
            Assert.Empty(ReadBackup(backupPath, source.Location, result).Warnings);
            Assert.Equal(expected, result.Query(BackupTests.AllValues));

            // Later changes are not read, so there has to be a warning.
            source.Execute($"DELETE FROM Items WHERE Id = 2; BACKUP DATABASE {source.Name} TO DISK = '{file}' WITH DIFFERENTIAL");
            using var second = new TestDatabase(Server.SqlServer);
            Assert.Contains("newer differential", Assert.Single(ReadBackup(backupPath, source.Location, second).Warnings));
            Assert.Equal(expected, second.Query(BackupTests.AllValues));

            // A login that may only create databases does not exist in the backup.
            var login = source.Name;
            source.Execute($"CREATE LOGIN {login} WITH PASSWORD = 'Passw0rd!x'; ALTER SERVER ROLE dbcreator ADD MEMBER {login}");
            try
            {
                var server = new SqlConnectionStringBuilder(source.Location) { UserID = login, Password = "Passw0rd!x" };
                Assert.Contains(
                    "sysadmin",
                    Assert.Throws<ConversionException>(() => ReadBackup(backupPath, server.ConnectionString, second)).Message);
            }
            finally
            {
                source.Execute($"DROP LOGIN {login}");
            }

            AssertNothingLeft(source, Server.SqlServer);
        }
        finally
        {
            source.Execute($"EXEC master.sys.xp_delete_files '{backupPath}'");
        }
    }

    [Fact]
    public void The_reason_is_shown_if_the_sql_server_can_not_open_the_file()
    {
        using var result = new TestDatabase(Server.SqlServer);

        var error = Assert.Throws<ConversionException>(() => ReadBackup("missing/folder.bak", result.Location, result));

        Assert.Contains("The SQL Server can't open missing/folder.bak", error.Message);
    }

    [Fact]
    public void A_cancelled_restore_leaves_nothing_on_the_server()
    {
        using var result = new TestDatabase(Server.MySql);
        File.WriteAllText(this.path, $"CREATE TABLE t (i int);{string.Concat(Enumerable.Repeat("INSERT INTO t VALUES (1);", 100_000))}");
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));

        using (var database = DatabaseType.MySqlScript.OpenSource(this.path, result.Location))
        {
            Assert.ThrowsAny<OperationCanceledException>(() => database.ReadDefinition(cancellation.Token));
        }

        AssertNothingLeft(result, Server.MySql);
    }

    private static DatabaseType GetScriptType(Server server) =>
        server == Server.PostgreSql ? DatabaseType.PostgreSqlScript : DatabaseType.MySqlScript;

    private static void AssertRows(TestDatabase result, string data)
    {
        Assert.Equal(
            $"""
             1|it's; 'ä' \|{data}|2026-01-02T03:04:05
             2|-- /* 漢 😀 {(data.Length > 10 ? "# @x ?" : "$1")} */|NULL|NULL
             """.ReplaceLineEndings("\n"),
            result.Query("SELECT Id, Text, CONVERT(varchar(100), Data, 2), CONVERT(varchar(30), Created, 126) FROM Items WHERE Id < 3 ORDER BY Id"));
        Assert.Equal("last", result.Query("SELECT Text FROM Items WHERE Id > 2"));
        result.Execute("INSERT INTO Items (Created) VALUES (NULL)");
        Assert.StartsWith("a;", result.Query("SELECT Text FROM Items WHERE Id = (SELECT MAX(Id) FROM Items)"));
        Assert.Equal(data.Length > 10 ? "9" : "8", result.Query("SELECT MAX(Id) FROM Items"));
    }

    /// <summary>
    /// Checks that the temporary databases are deleted. All tests that create some are in this collection, so they do not run at the same time.
    /// </summary>
    private static void AssertNothingLeft(TestDatabase database, Server server)
    {
        Assert.Equal(
            "0",
            database.Query(
                server switch
                {
                    Server.SqlServer => "SELECT count(*) FROM sys.databases WHERE name LIKE 'yafnet_converter_%'",
                    Server.PostgreSql => "SELECT count(*) FROM pg_database WHERE datname LIKE 'yafnet_converter_%'",
                    _ => "SELECT count(*) FROM information_schema.SCHEMATA WHERE SCHEMA_NAME LIKE 'yafnet_converter_%'"
                }));
    }

    private static ConversionResult ReadBackup(string path, string server, TestDatabase destination) =>
        Convert(DatabaseType.SqlServerBackup, path, server, destination);

    private static ConversionResult Convert(DatabaseType type, string path, string server, TestDatabase destination)
    {
        var warnings = new List<string>();
        ConversionResult result;
        using (var from = type.OpenSource(path, server, warnings))
        using (var to = destination.Type.OpenDestination(destination.Location, ConversionMode.CreateTables))
        {
            result = DatabaseConverter.Convert(from, to, new ConversionOptions(ConversionMode.CreateTables), cancellationToken: TestContext.Current.CancellationToken);
        }

        return result with { Warnings = [.. warnings, .. result.Warnings] };
    }

    private ConversionResult Read(Server server, TestDatabase destination)
    {
        using var database = new TestDatabase(server);
        return Convert(GetScriptType(server), this.path, database.Location, destination);
    }
}
