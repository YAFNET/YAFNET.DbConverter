# YAFNET.DbConverter

Moves a [YAF.NET](https://github.com/YAFNET/YAFNET) forum, or any other database, to a different type of database. Runs on Windows and Linux.

| | Source | Destination |
|---|---|---|
| SQL Server | yes | planned |
| SQLite | planned | yes |
| PostgreSQL | planned | planned |
| MySQL | planned | planned |
| Backup files | planned | planned |

## Move a forum

1. Update the forum to the version of YAF.NET you want to use. Source and destination must have the same version.
2. Install a new, empty forum with the new type of database. Use the same table prefix (`DatabaseObjectQualifier`).
3. Stop both forums.
4. Start the converter, select both databases and "Replace the data of an existing database".
5. Copy the uploaded files (`wwwroot/Uploads`), as they are not in the database.
6. Start the new forum, and log in with a user of the old one.

The tables are created by YAF.NET itself, so they are the same as in any other forum. If something fails or is cancelled, the destination stays as it was.

## Convert other databases

"Create a new database" creates the tables with their keys, indexes, foreign keys and default values. Views, triggers, check constraints, functions and stored procedures are not converted. The converter lists everything that was left out or is not exactly the same.

SQLite has no exact decimal numbers. Numbers with more than about 15 digits are rounded, which is reported too.

## Development

The .NET 11 SDK is needed. `YAFNET.DbConverter.Core` contains the conversion: each type of database implements `ISourceDatabase` to be read and `IDestinationDatabase` to be written, and knows nothing about the others.

```sh
dotnet build
dotnet test --project tests/YAFNET.DbConverter.Tests/YAFNET.DbConverter.Tests.csproj
```

Most tests need a SQL Server and are skipped without these environment variables:

| Variable | Value |
|---|---|
| `MSSQL_TEST_CONNECTION` | Connection string of a server on which the tests can create databases |
| `YAF_TEST_SOURCE` | Connection string of a forum, which is only read |
| `YAF_TEST_DESTINATION` | SQLite file of a newly installed forum, which is only read |

## License

[Apache License 2.0](LICENSE.md)
