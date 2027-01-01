# SQL command review (`CA2100`)

The command assignments were traced to their callers. No request value is used as an unescaped SQL fragment.

| Path | SQL text origin | Runtime values |
| --- | --- | --- |
| `DuckDbStore.MetricObservations.cs` | Generated `MetricObservationRow` column list and fixed query statement | Positional parameters for project, series, metric name and limit |
| `DuckDbStore.Metrics.cs` | Generated column lists; private migration calls select fixed table names | Positional parameters for project, series and measurement values |
| `DuckDbStore.Snapshots.cs` | Private snapshot readers receive generated table/column names and fixed ordering; writes use generated row SQL | Positional parameters and typed row binders |
| `DuckDbStore.InsertRowsStaged` | The statically selected row type generates every statement as a constant from its declared columns: the temporary table of a batch, the statement that moves the batch into the table, and the single-row insert | Row values go through DuckDB's appender into the temporary table, never into SQL text; a batch of one row and the occurrence number of a repeated key are bound parameters |
| `InterfacesSql` (`InterfacesSql.cs`, run by `DuckDbStore.Interfaces.cs`) | Built once from constants: attribute keys of the generated conventions library, SQL fragments of `DuckDbStoreLogic` and literal bounds | Positional parameters; the keys of `split_by`, as DuckDB JSON paths, and the texts of `names` are JSON in a bound parameter |
| `DuckDbStore.ExecutePragma` | Fixed SET statement names | Numeric options are formatted invariantly; string options use `EscapeSqlLiteral` |
| `DuckDbStore.HasRows` | Table names from the generated schema/migration catalog, quoted with `QuoteIdentifier` | No request input is concatenated |
| `DuckDbStore.ExecuteSchemaSql` | Generated DDL or private migration statements; discovered index names are checked against the declared catalog and quoted | No client SQL is accepted |

`EscapeSqlLiteral` doubles single quotes; `QuoteIdentifier` doubles identifier quotes. The schema/row generators remain the source of SQL shape. These review findings stay visible rather than being silenced with a severity override.
