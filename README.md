# <img src="src/YAFNET.DbConverter/Assets/icon.svg" alt="" width="48" height="48" align="center"> YAFNET.DbConverter

Moves a [YAF.NET](https://github.com/YAFNET/YAFNET) forum, or any other database, to a different type of database. Runs on Windows and Linux.

| | Connection | Backup file |
|---|---|---|
| SQL Server | yes | `.bak` |
| PostgreSQL | yes | `.sql` script |
| MySQL / MariaDB | yes | `.sql` script |
| SQLite | | the database file itself |

Each of them can be the source and the destination.

## Move a forum

1. Stop the old forum. If it is older than YAF.NET 4.2.0, update it first, or let the converter [upgrade a copy](#upgrade-an-old-forum).
2. Create an empty database on the new server. This is not needed for SQLite.
3. Start the converter, select both databases and "Replace the data of existing tables". The converter creates a new forum in the empty database, and fills it.
4. Set up the website of YAF.NET 4.2.2 or newer for the new type of database. Enter the connection string, and the same table prefix (`DatabaseObjectQualifier`) as before.
5. Copy the uploaded files (`wwwroot/uploads`), as they are not in the database.
6. Start the new forum, and log in with a user of the old one.

Only the tables of the forum are moved this way. If the database also contains other tables, the converter lists them at the end as not converted. To move them too, select "Create new tables" in step 3, which shows all tables to choose from.

To use another version of YAF.NET, install the new forum yourself before step 3, with the same version and table prefix as the old one. Stop it during the conversion.

The tables are created by YAF.NET itself, so they are the same as in any other forum. If something fails or is cancelled, the destination stays as it was, or contains a new, empty forum.

### Without a connection to the new server

Select a backup file as destination, and restore it on the server yourself. It contains the whole forum with all tables and views, so no forum has to be installed first. The old forum is stopped, and the uploaded files are copied, as above.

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

### From a backup file

Select the backup file as source. Only a server can read it, so the converter also needs the connection string of one, for example on your own computer. It restores the backup there to a temporary database, and deletes it at the end. Other databases on this server are not changed.

| File | Server | Create the file with |
|---|---|---|
| SQL Server backup file | SQL Server of the same or a newer version | SQL Server Management Studio, or `BACKUP DATABASE` |
| PostgreSQL script | PostgreSQL | `pg_dump -U postgres --file=yafnet.sql yafnet` |
| MySQL / MariaDB script | The same one as the source, MySQL or MariaDB | `mysqldump -u root -p --result-file=yafnet.sql yafnet`, or phpMyAdmin |

- SQL Server opens the `.bak` file itself, so it has to be on the same computer, in a folder the server can read. The user needs the server role `sysadmin`. On Windows, SQL Server Express LocalDB is the easiest way, as it can read all of your files: `Data Source=(localdb)\MSSQLLocalDB;Integrated Security=True`.
- If a `.bak` file contains several backups, the newest full one is used. Differential and log backups are not used.
- Scripts must be encoded as UTF-8 and contain only one database. They can be compressed with gzip (`.sql.gz`).
- pgAdmin creates files with the format "custom" by default. Select "Plain", or convert the file with `pg_restore --file=yafnet.sql yafnet.backup`.

### Upgrade an old forum

The converter can upgrade forums from YAF.NET 1.9.6 or newer to 4.2.2. It only does this with a copy, the source is never changed. So the source must be a backup file, which is restored to a temporary database, or a SQLite database. For a forum on a server, create a backup file as described above.

- With "Replace the data of existing tables" the copy is upgraded if the destination is empty or has the new version. For new tables and backup files the converter asks.
- The upgrade of forums older than YAF.NET 3.0 changes the names of the uploaded files, but the converter only has the database. If attachments are stored as files, it shows how to rename them in the folder `uploads`.
- The converter can't upgrade forums older than 1.9.6.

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

## Log files

If something goes wrong, the details are in the log files of the last days:

- Windows: `%LocalAppData%\YAFNET.DbConverter\logs`
- Linux: `~/.local/share/YAFNET.DbConverter/logs`

Connection strings are not logged, but the error messages of the databases can contain names of servers and users, or values of a row. Check the file before you attach it to a public issue.

## Development

The .NET 11 SDK is needed. `YAFNET.DbConverter.Core` contains the conversion: each type of database is a class derived from `SqlDatabase`, which knows nothing about the others. `SqlScript` and `SqlServerBackup` write the backup files, the classes derived from `RestoredBackup` read them. `DatabaseType` lists them all for the user interface.

`YAFNET.DbConverter.Forum` creates and upgrades forums with the packages of YAF.NET. It is a program of its own in the folder `forum`, as it needs other versions of some libraries than the user interface. The version of these packages is the one of the new forums: if it changes, also change `ForumVersion`, the steps above, and the files in the folder `resources`, which are from the folder `wwwroot/resources` of the website.

```sh
dotnet build
dotnet test --project tests/YAFNET.DbConverter.Tests/YAFNET.DbConverter.Tests.csproj
```

`LogTests` uses the windows without a screen and needs no server, like the tests with SQLite in `InstallTests`. Other tests are skipped if the environment variables they need are missing. On these servers the tests create temporary databases, and most tests need at least the SQL Server:

| Variable | Server |
|---|---|
| `MSSQL_TEST_CONNECTION` | SQL Server |
| `POSTGRESQL_TEST_CONNECTION` | PostgreSQL |
| `MYSQL_TEST_CONNECTION` | MySQL |
| `MARIADB_TEST_CONNECTION` | MariaDB |

`UpgradeTests` moves forums of old versions, from the upgrade tests of YAF.NET. For the backups of SQL Server `MSSQL_TEST_SNAPSHOTS` is also needed: the path of the folder `tests/YAFNET.DbConverter.Tests/Snapshots` on the server. LocalDB can't restore them.

`ForumTests` converts a forum in all directions, also with scripts, and compares every value. `YAF_TEST_SOURCE` is a forum on SQL Server, which is only read. `YAF_TEST_SQLSERVER`, `YAF_TEST_POSTGRESQL`, `YAF_TEST_MYSQL`, `YAF_TEST_MARIADB` and `YAF_TEST_SQLITE` (a file) are newly installed forums of the same version. **Their data is replaced.** `YAF_TEST_BACKUPS` is a folder with backups of the first one, named `postgresql*`, `mysql*`, `mariadb*` and `*.bak`. The last ones are read from the default backup folder of the server, the files here are only used for their names.

GitHub builds and tests every change. To publish a release, set the `<Version>` in `Directory.Build.props`, and push a tag with the same version, such as `v1.0.0`.

## License

[Apache License 2.0](LICENSE.md)
