# YAFNET.DbConverter

Moves a [YAF.NET](https://github.com/YAFNET/YAFNET) forum, or any other database, to a different type of database. Runs on Windows and Linux.

| | Source | Destination | Backup file as destination |
|---|---|---|---|
| SQL Server | yes | yes | `.bak` |
| PostgreSQL | yes | yes | `.sql` script |
| MySQL / MariaDB | yes | yes | `.sql` script |
| SQLite | yes | yes | the database file itself |

Backup files as source are planned.

## Move a forum

1. Update the forum to the version of YAF.NET you want to use. Source and destination must have the same version.
2. Install a new, empty forum with the new type of database. Use the same table prefix (`DatabaseObjectQualifier`).
3. Stop both forums.
4. Start the converter, select both databases and "Replace the data of existing tables".
5. Copy the uploaded files (`wwwroot/uploads`), as they are not in the database.
6. Start the new forum, and log in with a user of the old one.

The tables are created by YAF.NET itself, so they are the same as in any other forum. If something fails or is cancelled, the destination stays as it was.

### Without a connection to the new server

Select a backup file as destination, and restore it on the server yourself. It contains the whole forum with all tables and views, so no forum has to be installed first. Steps 1, 3 and 5 are the same as above.

| File | Restore |
|---|---|
| SQL Server backup file | With SQL Server Management Studio, or `RESTORE DATABASE` |
| PostgreSQL script | `psql -v ON_ERROR_STOP=1 -U postgres -d yafnet -f yafnet.sql` |
| MySQL / MariaDB script | `mysql --default-character-set=utf8mb4 --max-allowed-packet=1G -u root -p yafnet < yafnet.sql` |
| SQLite | Copy the file. Select "SQLite" and "Create new tables" to create it |

- The scripts need an empty database.
- Only SQL Server itself can create a `.bak` file, so the converter needs any SQL Server where it may create a temporary database, such as a local one. The backup can only be restored on the same or a newer version of SQL Server.
- The `.bak` file is copied from the server to your computer. This needs the permission `ADMINISTER BULK OPERATIONS`, and works up to 2 GB. Otherwise the file stays on the server, and the converter shows where.
- If rows refer to others that do not exist, the script for PostgreSQL shows a warning and leaves out the foreign key. The one for MySQL does not check this.

With "Create new tables" the same can be done directly in an empty database on a server.

### MySQL and MariaDB

- YAF.NET creates the columns for attachments and avatars with the type `blob`, which only allows 64 KB. If the old forum stores larger files in the database, the converter stops with a message. Enlarge the columns of the new forum first (not needed for new tables and scripts, they allow 4 GB):

  ```sql
  ALTER TABLE yaf_Attachment MODIFY FileData longblob;
  ALTER TABLE yaf_User MODIFY AvatarImage longblob;
  ```

- Dates are stored without fractions of a second, as YAF.NET uses the type `datetime`.
- Triggers in the destination have to be removed during the conversion.

## Convert other databases

"Create new tables" and the backup files contain the tables with their keys, indexes, foreign keys and default values. Views (except those of YAF.NET), triggers, check constraints, functions and stored procedures are not converted. The converter lists everything that was left out or is not exactly the same.

For SQLite the file is created too. On a server the database must already exist, and must not have tables with the same names.

Some differences between the databases remain:

- SQLite has no exact decimal numbers. Numbers with more than about 15 digits are rounded, which is reported.
- PostgreSQL and MySQL store 6 digits of a second, SQL Server 7. Rounded dates are reported.
- PostgreSQL has no time zone in `timestamptz`: the moment is the same, but the original offset is lost.
- PostgreSQL compares texts with regard to upper and lower case, the others usually do not.
- Characters that do not exist in the code page of a `varchar` column of SQL Server are replaced by the server. Columns created by the converter use `nvarchar`.

## Development

The .NET 11 SDK is needed. `YAFNET.DbConverter.Core` contains the conversion: each type of database is a class derived from `SqlDatabase`, which knows nothing about the others. `SqlScript` and `SqlServerBackup` write the backup files. `DatabaseType` lists them all for the user interface.

```sh
dotnet build
dotnet test --project tests/YAFNET.DbConverter.Tests/YAFNET.DbConverter.Tests.csproj
```

Tests are skipped if the environment variables they need are missing. On these servers the tests create temporary databases, and most tests need at least the SQL Server:

| Variable | Server |
|---|---|
| `MSSQL_TEST_CONNECTION` | SQL Server |
| `POSTGRESQL_TEST_CONNECTION` | PostgreSQL |
| `MYSQL_TEST_CONNECTION` | MySQL |
| `MARIADB_TEST_CONNECTION` | MariaDB |

`ForumTests` converts a forum in all directions, also with scripts, and compares every value. `YAF_TEST_SOURCE` is a forum on SQL Server, which is only read. `YAF_TEST_SQLSERVER`, `YAF_TEST_POSTGRESQL`, `YAF_TEST_MYSQL`, `YAF_TEST_MARIADB` and `YAF_TEST_SQLITE` (a file) are newly installed forums of the same version. **Their data is replaced.**

## License

[Apache License 2.0](LICENSE.md)
