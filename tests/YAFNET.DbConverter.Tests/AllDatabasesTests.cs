// Copyright (c) 2026-2027 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.Tests;

using Xunit;

/// <summary>
/// Tests that run with each type of database.
/// </summary>
public class AllDatabasesTests
{
    private const string Types =
        """
        CREATE TABLE Types (
            Id int IDENTITY PRIMARY KEY, Flag bit NOT NULL DEFAULT 1, Tiny tinyint, Small smallint, Big bigint,
            Price decimal(18,4) DEFAULT 1.5, Huge decimal(38,10), Amount money, Number float, Single real,
            Name nvarchar(50) NOT NULL DEFAULT N'it''s \ ok', Code varchar(20), Text nvarchar(max), Data varbinary(max),
            Created datetime2(6) DEFAULT sysutcdatetime(), Old datetime, Day date, Clock time(6),
            Moment datetimeoffset(6), Token uniqueidentifier DEFAULT newid())
        """;

    private const string TypeValues =
        """
        INSERT INTO Types VALUES
        (0, 0, -32768, -9223372036854775808, 12345678901234.5678, 1234567890123456789012345678.0123456789, -922337203685477.5808,
         0.1, 0.1, N'', 'a', N'line 1' + CHAR(13) + CHAR(10) + N'line 2' + CHAR(9) + N'tab \n \\ ''quote'' "double" ` \N {0} @x $1',
         0x00FF5C270A, '2026-01-02 03:04:05.123456', '2000-02-29 23:59:59.990', '0001-01-01', '23:59:59.999999',
         '2026-06-01 12:00:00 +00:00', '00112233-4455-6677-8899-AABBCCDDEEFF'),
        (1, 255, 32767, 9223372036854775807, -0.0001, -0.0000000001, 922337203685477.5807,
         1.7976931348623157E+308, 3.4028235E+38, N'äöü 漢字 😀', 'b', N'', 0x, '9999-12-31 23:59:59.999999', '1753-01-01',
         '9999-12-31', '00:00:00', '2026-06-01 00:00:00 +00:00', '00000000-0000-0000-0000-000000000000'),
        (1, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, N'null', NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL)
        """;

    private const string TypeQuery =
        """
        SELECT Id, CONVERT(int, Flag), CONVERT(int, Tiny), Small, Big, CONVERT(varchar(60), CONVERT(decimal(18,4), Price)),
               CONVERT(varchar(60), CONVERT(decimal(38,10), Huge)), CONVERT(varchar(60), CONVERT(decimal(19,4), Amount)),
               CONVERT(varchar(60), Number, 3), CONVERT(varchar(60), CONVERT(real, Single), 3), Name, Code, Text,
               CONVERT(varchar(max), Data, 2), CONVERT(varchar(60), CONVERT(datetime2(6), Created), 126),
               CONVERT(varchar(60), CONVERT(datetime2(2), Old), 126), CONVERT(varchar(60), Day, 126),
               CONVERT(varchar(60), CONVERT(time(6), Clock), 126),
               CONVERT(varchar(60), CONVERT(datetimeoffset(6), Moment), 126), CONVERT(varchar(60), Token)
        FROM Types ORDER BY Id
        """;

    public static TheoryData<Server> Servers => [.. Enum.GetValues<Server>()];

    [Theory]
    [MemberData(nameof(Servers))]
    public void All_values_survive_a_round_trip(Server server)
    {
        using var source = new TestDatabase(Server.SqlServer);
        using var middle = new TestDatabase(server);
        using var result = new TestDatabase(Server.SqlServer);
        source.Execute(Types);
        source.Execute(TypeValues);

        var expected = source.Query(TypeQuery);
        var first = source.ConvertTo(middle, ConversionMode.CreateTables);
        var second = middle.ConvertTo(result, ConversionMode.CreateTables);
        var actual = result.Query(TypeQuery);

        if (server == Server.Sqlite)
        {
            // SQLite stores numbers as double, which has only about 15 digits.
            Assert.Contains(first.Warnings, text => text.Contains("Types.Huge have too many digits"));
            Assert.Equal(WithoutNumbers(expected), WithoutNumbers(actual));
        }
        else
        {
            Assert.Equal(expected, actual);
            Assert.Empty(first.Warnings.Concat(second.Warnings));
        }

        static string WithoutNumbers(string rows) =>
            string.Join('\n', rows.Split("\n").Select(row => row.Split('|')).Select(row => string.Join('|', row.Where((_, i) => i is < 5 or > 7))));
    }

    [Theory]
    [MemberData(nameof(Servers))]
    public void Existing_tables_are_replaced(Server server)
    {
        using var source = CreateShop();
        using var template = CreateShop();
        using var destination = new TestDatabase(server);
        template.ConvertTo(destination, ConversionMode.CreateTables);

        source.Execute("DELETE FROM Orders; DELETE FROM Customers");
        source.Execute("SET IDENTITY_INSERT Customers ON; INSERT INTO Customers (Id, Name, ParentId) VALUES (0, 'Zero', 7), (7, 'Seven', NULL), (9, 'Nine', 0); SET IDENTITY_INSERT Customers OFF");
        source.Execute("INSERT INTO Customers (Name) VALUES ('deleted'); DELETE FROM Customers WHERE Name = 'deleted'");
        source.Execute("INSERT INTO Orders (CustomerId, Number) VALUES (9, 'A'), (9, 'B'), (0, 'C')");

        var result = source.ConvertTo(destination, ConversionMode.ReplaceData);

        Assert.Empty(result.Warnings);
        Assert.Equal(6, result.Rows);
        Assert.Equal("0|Zero|7\n7|Seven|NULL\n9|Nine|0", destination.Query("SELECT \"Id\", \"Name\", \"ParentId\" FROM \"Customers\" ORDER BY \"Id\""));

        // The number of the deleted row is not used again.
        destination.Execute("INSERT INTO \"Customers\" (\"Name\") VALUES ('new')");
        Assert.Equal("11", destination.Query("SELECT max(\"Id\") FROM \"Customers\""));

        // The constraints still work.
        destination.Execute("INSERT INTO \"Orders\" (\"CustomerId\", \"Number\") VALUES (11, 'D')");
        Assert.ThrowsAny<Exception>(() => destination.Execute("INSERT INTO \"Orders\" (\"CustomerId\", \"Number\") VALUES (11, 'D')"));
        if (server != Server.Sqlite)
        {
            Assert.ThrowsAny<Exception>(() => destination.Execute("INSERT INTO \"Orders\" (\"CustomerId\", \"Number\") VALUES (99, 'E')"));
        }
    }

    [Theory]
    [MemberData(nameof(Servers))]
    public void The_structure_survives_a_round_trip(Server server)
    {
        using var source = CreateShop();
        using var middle = new TestDatabase(server);
        using var result = new TestDatabase(Server.SqlServer);

        Assert.Empty(source.ConvertTo(middle, ConversionMode.CreateTables).Warnings);
        Assert.Empty(middle.ConvertTo(result, ConversionMode.CreateTables).Warnings);

        Assert.Equal("2", result.Query("SELECT count(*) FROM sys.foreign_keys WHERE is_not_trusted = 0"));
        Assert.Equal("CASCADE", result.Query("SELECT delete_referential_action_desc FROM sys.foreign_keys WHERE parent_object_id = OBJECT_ID('Orders')"));
        Assert.Equal("1", result.Query("SELECT count(*) FROM sys.indexes WHERE object_id = OBJECT_ID('Orders') AND is_unique = 1 AND is_primary_key = 0"));
        Assert.Equal("1", result.Query("SELECT count(*) FROM sys.index_columns WHERE object_id = OBJECT_ID('Orders') AND is_descending_key = 1"));
        Assert.Equal("Id", result.Query("SELECT name FROM sys.identity_columns WHERE object_id = OBJECT_ID('Customers')"));

        // The default values, and the numbering of the deleted row.
        result.Execute("INSERT INTO Customers (Name) VALUES ('new')");
        Assert.Equal(@"4|5|it's \ ok", result.Query("SELECT Id, CONVERT(int, Level), Note FROM Customers WHERE Name = 'new'"));
    }

    [Theory]
    [MemberData(nameof(Servers))]
    public void A_failure_changes_nothing(Server server)
    {
        using var source = CreateShop();
        using var destination = new TestDatabase(server);
        source.ConvertTo(destination, ConversionMode.CreateTables);
        var expected = destination.Query("SELECT \"Id\", \"Name\" FROM \"Customers\" ORDER BY \"Id\"");
        Assert.NotEmpty(expected);

        // Both rows have the same number in the destination, where the index is still unique.
        source.Execute("DROP INDEX Number ON Orders; INSERT INTO Orders (CustomerId, Number) SELECT CustomerId, Number FROM Orders; UPDATE Customers SET Name = 'changed'");

        var error = Assert.Throws<ConversionException>(() => source.ConvertTo(destination, ConversionMode.ReplaceData));
        Assert.Contains("Orders", error.Message);
        Assert.Equal(expected, destination.Query("SELECT \"Id\", \"Name\" FROM \"Customers\" ORDER BY \"Id\""));

        destination.Execute("INSERT INTO \"Customers\" (\"Name\") VALUES ('new')");
        Assert.Equal("4", destination.Query("SELECT max(\"Id\") FROM \"Customers\""));
    }

    [Theory]
    [MemberData(nameof(Servers))]
    public void Missing_rows_of_foreign_keys_are_reported(Server server)
    {
        using var source = CreateShop();
        using var destination = new TestDatabase(server);
        using var created = new TestDatabase(server);
        source.ConvertTo(destination, ConversionMode.CreateTables);
        source.Execute("ALTER TABLE Orders NOCHECK CONSTRAINT ALL; UPDATE Orders SET CustomerId = 99 WHERE Id = 1; ALTER TABLE Orders WITH NOCHECK CHECK CONSTRAINT ALL");

        Assert.Contains("Orders", Assert.Single(source.ConvertTo(destination, ConversionMode.ReplaceData).Warnings));
        Assert.Contains("Orders", Assert.Single(source.ConvertTo(created, ConversionMode.CreateTables).Warnings));
        Assert.Equal("99", destination.Query("SELECT \"CustomerId\" FROM \"Orders\" WHERE \"Id\" = 1"));
        Assert.Equal("99", created.Query("SELECT \"CustomerId\" FROM \"Orders\" WHERE \"Id\" = 1"));
    }

    [Theory]
    [MemberData(nameof(Servers))]
    public void A_database_is_not_converted_to_itself(Server server)
    {
        using var source = CreateShop();
        using var database = new TestDatabase(server);
        source.ConvertTo(database, ConversionMode.CreateTables);

        Assert.Throws<ConversionException>(() => database.ConvertTo(database, ConversionMode.ReplaceData));
        Assert.Equal("2", database.Query("SELECT count(*) FROM \"Customers\""));
    }

    [Theory]
    [InlineData(Server.SqlServer)]
    [InlineData(Server.PostgreSql)]
    [InlineData(Server.MySql)]
    [InlineData(Server.MariaDb)]
    public void New_tables_never_replace_existing_ones(Server server)
    {
        using var source = CreateShop();
        using var destination = new TestDatabase(server);
        destination.Execute("CREATE TABLE \"Orders\" (\"Id\" int)");

        Assert.Throws<ConversionException>(() => source.ConvertTo(destination, ConversionMode.CreateTables));
        Assert.Equal("0", destination.Query("SELECT count(*) FROM information_schema.tables WHERE table_name = 'Customers'"));
        Assert.Equal("0", destination.Query("SELECT count(*) FROM \"Orders\""));
    }

    [Theory]
    [InlineData(Server.SqlServer)]
    [InlineData(Server.PostgreSql)]
    [InlineData(Server.MySql)]
    [InlineData(Server.MariaDb)]
    public void New_tables_are_removed_after_a_failure(Server server)
    {
        using var source = CreateShop();
        using var destination = new TestDatabase(server);
        using var cancellation = new CancellationTokenSource();

        Assert.ThrowsAny<OperationCanceledException>(
            () =>
            {
                using var from = source.Type.OpenSource(source.Location);
                using var to = destination.Type.OpenDestination(destination.Location, ConversionMode.CreateTables);
                DatabaseConverter.Convert(
                    from,
                    to,
                    new ConversionOptions(ConversionMode.CreateTables),
                    progress =>
                    {
                        if (progress.Message.Contains("Orders"))
                        {
                            cancellation.Cancel();
                        }
                    },
                    cancellation.Token);
            });

        Assert.Equal("0", destination.Query("SELECT count(*) FROM information_schema.tables WHERE table_name IN ('Customers', 'Orders')"));
    }

    [Theory]
    [InlineData(Server.SqlServer)]
    [InlineData(Server.PostgreSql)]
    [InlineData(Server.MySql)]
    [InlineData(Server.MariaDb)]
    public void Values_that_do_not_fit_are_an_error(Server server)
    {
        using var source = CreateShop();
        using var destination = new TestDatabase(server);
        destination.Execute("CREATE TABLE \"Customers\" (\"Id\" int PRIMARY KEY, \"Name\" varchar(3), \"Note\" varchar(50))");

        var error = Assert.Throws<ConversionException>(() => source.ConvertTo(destination, ConversionMode.ReplaceData));
        Assert.Contains("column Name", error.Message);
    }

    [Theory]
    [InlineData(Server.SqlServer, "ALTER DATABASE CURRENT SET RECURSIVE_TRIGGERS OFF", "CREATE TRIGGER Log ON Customers AFTER INSERT AS DELETE FROM Orders")]
    [InlineData(
        Server.PostgreSql,
        "CREATE FUNCTION log() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'trigger was called'; END $$",
        "CREATE TRIGGER log BEFORE INSERT ON \"Customers\" FOR EACH ROW EXECUTE FUNCTION log()")]
    [InlineData(Server.Sqlite, "SELECT 1", "CREATE TRIGGER log BEFORE INSERT ON Customers BEGIN SELECT RAISE(ABORT, 'trigger was called'); END")]
    public void Triggers_are_not_called_and_kept(Server server, string preparation, string trigger)
    {
        using var source = CreateShop();
        using var destination = new TestDatabase(server);
        source.ConvertTo(destination, ConversionMode.CreateTables);
        destination.Execute(preparation);
        destination.Execute(trigger);

        Assert.Empty(source.ConvertTo(destination, ConversionMode.ReplaceData).Warnings);
        Assert.Equal("2", destination.Query("SELECT count(*) FROM \"Orders\""));
        if (server == Server.SqlServer)
        {
            destination.Execute("INSERT INTO Customers (Name) VALUES ('new')");
            Assert.Equal("0", destination.Query("SELECT count(*) FROM Orders"));
        }
        else
        {
            Assert.ThrowsAny<Exception>(() => destination.Execute("INSERT INTO \"Customers\" (\"Name\") VALUES ('new')"));
        }
    }

    [Theory]
    [InlineData(Server.MySql)]
    [InlineData(Server.MariaDb)]
    public void Triggers_of_mysql_are_an_error(Server server)
    {
        using var source = CreateShop();
        using var destination = new TestDatabase(server);
        source.ConvertTo(destination, ConversionMode.CreateTables);
        destination.Execute("CREATE TRIGGER log BEFORE INSERT ON \"Customers\" FOR EACH ROW SET NEW.\"Note\" = 'trigger'");

        var error = Assert.Throws<ConversionException>(() => source.ConvertTo(destination, ConversionMode.ReplaceData));
        Assert.Contains("trigger log", error.Message);
    }

    private static TestDatabase CreateShop()
    {
        var database = new TestDatabase(Server.SqlServer);
        database.Execute(
            """
            CREATE TABLE Customers (Id int IDENTITY PRIMARY KEY, Name nvarchar(50) NOT NULL, Level smallint NOT NULL DEFAULT 5,
                                    Note nvarchar(50) DEFAULT N'it''s \ ok',
                                    ParentId int CONSTRAINT FK_Parent REFERENCES Customers (Id));
            CREATE TABLE Orders (Id int IDENTITY PRIMARY KEY,
                                 CustomerId int NOT NULL CONSTRAINT FK_Customer REFERENCES Customers (Id) ON DELETE CASCADE,
                                 Number nvarchar(50) NOT NULL);
            CREATE UNIQUE INDEX Number ON Orders (CustomerId, Number DESC);
            INSERT INTO Customers (Name, ParentId) VALUES ('First', NULL), ('Second', 1), ('Third', NULL);
            DELETE FROM Customers WHERE Id = 3;
            INSERT INTO Orders (CustomerId, Number) VALUES (1, 'A'), (2, 'A');
            """);
        return database;
    }
}
