# SQL Query Optimiser

A Windows desktop application for inspecting SQL Server column dependencies and existing indexes. The editor never executes the supplied SQL. Edits are in memory only.

## Getting started

Install the .NET 10 SDK on Windows. Open SqlQueryOptimiser.sln or run these commands from the repository root.

```powershell
dotnet build -c Release
dotnet test -c Release
dotnet run --project src/SqlQueryOptimiser.Wpf
```

## Using the editor

1. Enter a SQL Server instance or keep (localdb)\MSSQLLocalDB. Connect uses your Windows identity and lists accessible online databases through master. For a trusted development instance such as localhost with a self-signed certificate, select **Trust server certificate** before connecting. This skips certificate validation while keeping encryption enabled for SQL Server. The option defaults to off and resets when the server changes.
2. Choose a database, paste a SELECT statement or open a .sql file, and choose Analyse or press Ctrl+Enter. Only catalog queries run against the server.
3. Filter the required columns by table, alias or column name. Ref distinguishes repeated occurrences. Indexed marks an explicit key or included column in an enabled index.
4. Select any column to inspect indexes for its entire table occurrence. Filtering the grid leaves the full coverage calculation intact. Seek potential and its reason appear alongside coverage. Drag the gaps between panels to resize them.
5. Open **Expanded SQL** to inspect or copy the read-only expansion. The original editor text stays unchanged.

## Dependencies

- Core owns the SQL Server analysis model, analysis interfaces and external resource contracts.
- Infrastructure implements Core interfaces for external resources. It includes a text file reader, ScriptDom parser, SQL connection factory and object catalog.
- ViewModels depends only on Core and manages connection, editor, command and grid state.
- Wpf hosts the views and wires infrastructure into view models.

## SQL Server analysis contracts

The contracts in [Core/Analysis](src/SqlQueryOptimiser.Core/Analysis) define the planned pipeline. The parser, object catalog, recursive query expander and dependency analyser are implemented. The WPF application uses these stages through IDependencyService. Plan inspection, profiling and optimisation are pending.

1. IQueryAnalyser accepts an AnalysisRequest. IQueryParser identifies references in T-SQL.
2. IQueryExpander uses IObjectCatalog to resolve tables, views and functions. Preserve each reference ID throughout expansion so aliases and self-joins remain distinct.
3. IDependencyAnalyser maps column uses and candidate indexes to each occurrence.
4. IEstimatedPlanProvider retrieves the original estimated plan. ICardinalityProfiler separates estimates from observed counts.
5. IQueryOptimiser proposes rewrites for later equivalence and performance checks. Ordered plan inputs represent the join tree.

Profiling defaults to estimates only. ProfilingPolicy.AllowLiveCounts(100000) illustrates an inclusive limit of 100,000 rows per underlying table. Unknown sizes, incomplete resolution and oversized tables must block live probes. The example limit is not a default. The infrastructure implementation will need to enforce these checks before running probes.

## Parsing T-SQL

ScriptDomQueryParser implements IQueryParser using the SQL Server 170 grammar with quoted identifiers enabled. It accepts SELECT statements across batches and rejects SELECT INTO and other statement types. It never executes SQL. Parsing is not a safety check for execution.

Occurrences are numbered from one in source order. CTE names use ordinal case-insensitive comparison by default. Pass StringComparer.Ordinal for case-sensitive matching. Qualified function calls are candidates until metadata resolution can distinguish functions from methods. No database connection is required for the xUnit tests.

## SQL Server catalog

Construct SqlObjectCatalog with an IDbConnectionFactory such as SqlConnectionFactory(connectionString). Supply the connection string at runtime. The catalog uses the selected database and login, and resolves unqualified names through SQL Server. Other databases and linked servers are outside its scope.

FindAsync returns null for missing, invisible or unsupported objects. It supports user tables, views and T-SQL scalar, inline and multi-statement table-valued functions. Module text may be null for encrypted modules or when the login lacks definition visibility. Database errors propagate to the caller.

ApproximateTableRows sums sys.partitions counts across the heap or clustered index only. This value is an estimate and cannot authorise live profiling. Views and functions have no table row count.

The unit tests run without SQL Server. To include the optional integration test on Windows with MSSQLLocalDB installed, run the following in PowerShell. It creates uniquely named objects in tempdb inside a transaction that rolls back.

```powershell
$env:RUN_LOCALDB_TESTS = '1'
dotnet test -c Release
```

## Recursive expansion

Pass a ParsedQuery to ScriptDomQueryExpander with an IObjectCatalog. ExpandedQuery.UnderlyingTables lists each resolved base table occurrence. Follow ExpandedFrom to its parent reference. A repeated object on the active path produces a circular dependency warning. Shared branches remain independent. Metadata is cached per request.

ExpandedSql is a diagnostic preview only. Never execute it or assume equivalence. Simple views and inline table-valued functions appear as derived tables where possible. Scalar and multi-statement functions retain their calls with commented definitions. Dependencies include all statically visible branches, even ones that may never execute. Missing definitions, unresolved objects, cycles and expansion limits produce diagnostics. Treat those results as incomplete. The traversal limits are 32 nested modules and 10,000 references for recursive expansion.

## Column dependencies

ScriptDomDependencyAnalyser.Analyse consumes an ExpandedQuery without database access. Match each dependency to its table occurrence by ReferenceId. Each required column can have several roles, including projection, filter, join, grouping, ordering and function argument. The analyser uses original T-SQL and module definitions so it can trace renamed outputs through views, CTEs and derived tables. Procedural functions are analysed by statement, without modelling variable values or branch execution.

CandidateIndexes lists enabled, unfiltered rowstore indexes that cover all identified columns. Clustered indexes contain the full row. Nonclustered coverage includes key columns, included columns and implicit clustered keys. The catalog omits filtered indexes when their predicates are hidden. A candidate does not imply a seek or a cheaper plan. Binding warnings or incomplete expansion suppress suggestions for the query. Review diagnostics before relying on results.

## Seek potential and SARGability

The index grid estimates whether a predicate can supply search bounds on a rowstore index. Analysis uses the parsed predicates and resolved table occurrences. It does not request a plan, run editor SQL or test whether the optimiser would prefer a scan.

- **Yes** indicates a usable leading equality or range. The reason lists the contiguous key prefix. A gap or range stops further key matching.
- **Conditional** indicates that a leading join equality depends on the join order and physical join algorithm.
- **No** indicates a disabled index, missing leading-key predicate or a recognised obstacle such as arithmetic on the key or a leading LIKE wildcard. Included columns cannot supply seek bounds.
- **Unknown** covers incomplete metadata, unproved filtered-index predicates, unsupported index types and uncertain expressions such as disjunctions, conversions and parameterised LIKE patterns.

These are syntactic estimates. Implicit type conversions, collation, computed columns, parameter values and SQL Server rewrites can change the actual access path. Simple aliases pass through to their source columns. Complex expressions and outer joins may remain unknown.

## Index rows and storage

Approx. rows and Used size sum SQL Server partition statistics by index before joining key and included columns. Filtered indexes have their own counts. Both columns sort numerically. Counts are metadata estimates, unsuitable for enforcing hard table limits.

Used size measures used pages at 8 KiB per page, including index structure, large objects and row overflow. Clustered indexes include table data. It excludes unused reserved space. If permission to read sys.dm_db_partition_stats is denied, the catalog retries with sys.partitions for counts. A dash marks an unavailable value, distinct from zero.
