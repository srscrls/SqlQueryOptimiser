# SQL Query Optimiser

A Windows desktop starter for SQL analysis. Paste SQL or open a .sql file to edit it in memory. Saving, database access and query analysis are pending.

## Getting started

Install the .NET 10 SDK on Windows. Open SqlQueryOptimiser.sln or run these commands from the repository root.

```powershell
dotnet build -c Release
dotnet run --project src/SqlQueryOptimiser.Wpf
```

## Dependencies

- Core owns the file reader and database connection contracts.
- Infrastructure implements Core interfaces for external resources. Currently it provides a text file reader.
- ViewModels depends only on Core and manages editor state.
- Wpf hosts the views and wires infrastructure into view models.

## Planned analysis

Choose a database engine before implementing dialect-specific parsing and metadata access. Resolve views and functions, track required columns and indexes, and report estimates separately from observed row counts. Define table size limits before enabling live profiling.

Compare candidate rewrites using execution plans. Check result equivalence and measure join order, seek versus scan, and join strategies before suggesting hints.
