# SQL Query Optimiser

A Windows desktop application for inspecting SQL Server column dependencies and existing indexes. Analyse reads metadata and, with **Sample index sizes** enabled, aggregate size measurements from the referenced tables. Clear this option for metadata-only analysis. The Comparison tab can explicitly run the original and optimised queries. Edits are in memory only.

## Comparing queries

After analysis, review **Optimised SQL** or **Materialisation**. In **Comparison**, choose **Compare optimised** or **Compare materialised** to run the original SELECT followed by that alternative under your Windows identity. Only use SQL you trust. Buttons are enabled when the corresponding preview is available. Cancel stops the current comparison. Each command has a 120-second timeout.

The original runs first on the same connection. The second run may benefit from caching. No caches are cleared. The app consumes the results and compares row counts without storing or checking the values. English SQL Server STATISTICS IO and TIME messages supply logical reads (including LOB reads), CPU and elapsed time, excluding compilation. The comparison groups repeated table names and includes internal worktables in actual totals. Estimate error is optimised reads minus the recommended plan's estimated logical page visits.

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

## Navigating results

The left menu groups the views by task. **Explore** shows columns, filters, joins, relationships, query blocks and expanded SQL. **Plan** covers costs, join order, combinations, index recommendations and materialisation. **Verify** contains the optimised SQL and comparison. CPU calibration is under **Tools**. The I/O benchmark opens separately from the top bar.

- Press **F6** to hide the editor and connection controls. Press it again to restore the previous split.
- Choose **Hide menu** to give wide grids the full window width. **Show menu** restores navigation.
- Drag the horizontal dividers to resize related panels. Hover over a clipped cell to read its value.
- Use **Wrap lines** in Expanded SQL or Optimised SQL. Select a strategy in Query blocks and open **Strategy SQL** for its preview.

## Dependencies

- Core owns the SQL Server analysis model, analysis interfaces and external resource contracts.
- Infrastructure implements Core interfaces for external resources. It includes a text file reader, ScriptDom parser, SQL connection factory and object catalog.
- ViewModels depends only on Core and manages connection, editor, command and grid state.
- Wpf hosts the views and wires infrastructure into view models. Each results screen has its own control in [Views](src/SqlQueryOptimiser.Wpf/Views). Secondary windows live in [Dialogs](src/SqlQueryOptimiser.Wpf/Dialogs) and shared styles in [Themes](src/SqlQueryOptimiser.Wpf/Themes).

Code and tests are grouped by feature within each project. Top-level classes, records, interfaces and enums each have a file named after the type. Private nested implementation details stay in the owner's file. Folder names organise the source tree while existing namespaces preserve the public API.

## SQL Server analysis contracts

The [analysis contracts](src/SqlQueryOptimiser.Core/Contracts) define the pipeline. The WPF application uses the parser, object catalog, recursive query expander and dependency analyser through IDependencyService. The join planner and SQL generator handle supported query shapes.

1. IQueryAnalyser accepts an AnalysisRequest. IQueryParser identifies references in T-SQL.
2. IQueryExpander uses IObjectCatalog to resolve tables, views and functions. Preserve each reference ID throughout expansion so aliases and self-joins remain distinct.
3. IDependencyAnalyser maps column uses and candidate indexes to each occurrence.
4. IEstimatedPlanProvider retrieves the original estimated plan. ICardinalityProfiler separates estimates from observed counts.
5. IQueryOptimiser proposes rewrites for later equivalence and performance checks. Ordered plan inputs represent the join tree.

## Parameter sensitivity

Analyse a query with a direct equality or range comparison such as `WHERE a.CompanyRef = @company`. Enter a baseline such as `@company=79` in Parameters. Open **Verify → Parameter sensitivity**, select the parameter and click **Compare values**. Other parameters stay fixed. To test specific values, enter one number or single-quoted string per line in **Additional values**.

The application reuses the loaded statistics and compares estimated logical reads without executing the query. **Changes only** keeps the baseline visible alongside alternatives that change the recommended plan. A different row estimate alone does not count as a plan change. Compare the selected plan with the baseline to see changes in access paths, join order or join methods.

Skew compares the frequency at a histogram boundary with the average frequency per distinct value. Filter estimates also account for other predicates. Histogram samples and representative range values can miss skew or a plan transition. These results describe the application's recommendations, not SQL Server's cached plans or exact switching thresholds.

## Actual cardinality

After analysis, open **Verify → Cardinality**. Select a stage and expand **Selected count SQL** to inspect the read-only statement. Estimates come from the application's model. **Run counts** is opt-in and uses the current database and parameter values. It issues separate generated COUNT_BIG statements without executing the submitted projection or applying any index suggestions. The measurements are logical intermediate row counts for the proposed join order, independent of the physical operators SQL Server chooses.

- **Predicate** measures a single conjunct in isolation. **Filter** measures the combined local predicates. **Show unfiltered tables** also displays base counts.
- Each join counts all rows produced through that step within its scope, including duplicate matches and null-extended rows from supported left joins. **Group by** counts groups, including NULL keys. Counts precede final ordering, TOP and pagination.
- Difference is observed rows minus estimated rows. Relative error divides that difference by estimated rows. A dash indicates an unavailable estimate or an undefined percentage. The estimates and generated plan stay unchanged.

The initial editable limit is 100,000 rows per distinct base table before filters. Each table is checked with a bounded count up to the limit plus one. If any exceeds the limit, no stage probes run. Choose a limit appropriate for the database. A table limit cannot bound the size of intermediate joins. Statements may be expensive and may observe concurrent changes. Cancel stops the run. Each command times out after 120 seconds.

Supported shapes include local base tables, simple comparisons and supplied parameters, supported join plans, ordinary column grouping and the grouped derived-table plan. Incomplete metadata, row-level security, cross-database references, unsupported predicates, HAVING, grouping sets and unsupported nested scopes skip profiling. Diagnostics explain skipped runs.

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

ExpandedSql is a diagnostic preview only. Never execute it or assume equivalence. Simple views and inline table-valued functions appear as derived tables where possible. The expander tracks the SELECT that owns each occurrence, including views inside CTEs and derived tables. It recursively passes required columns to nested views where binding is unambiguous. For a leading view that projects direct columns over inner joins, the analyser can flatten the view and remove an outer inner join to the same table when equality on a non-null, single-column unique key proves it selects the same row. Extra conditions, outer joins and conflicting aliases prevent that rewrite. Dependency and index analysis use the same pruned definition per view occurrence. Unsupported shapes retain the full definition. Scalar and multi-statement functions retain their calls with commented definitions. Dependencies include all statically visible branches, even ones that may never execute. Missing definitions, unresolved objects, cycles and expansion limits produce diagnostics. Treat those results as incomplete. The traversal limits are 32 nested modules and 10,000 references for recursive expansion.

Open **Query blocks → View joins** to inspect join decisions by view occurrence. An unused LEFT JOIN can be removed when its ON equalities cover a unique key, including a filtered unique key if the predicates prove its filter. A simple duplicate-insensitive DISTINCT can also absorb duplicate matches. For INNER JOIN elimination the analyser requires a trusted enabled foreign key, non-null referencing columns and an unconditional unique target key. Identical integer or uniqueidentifier keys can replace the referenced key while preserving output labels. Additional filters, ambiguous bindings, missing information and unsupported shapes can prevent pruning. Review diagnostics for self-comparisons and possible Cartesian joins. The analyser does not automatically correct suspicious predicates.

## Column dependencies

ScriptDomDependencyAnalyser.Analyse consumes an ExpandedQuery without database access. Match each dependency to its table occurrence by ReferenceId. Each required column can have several roles, including projection, filter, join, grouping, ordering and function argument. The analyser uses original T-SQL and module definitions so it can trace renamed outputs through views, CTEs and derived tables. Procedural functions are analysed by statement, without modelling variable values or branch execution.

CandidateIndexes lists eligible rowstore indexes that cover all identified columns. Clustered indexes contain the full row. Nonclustered coverage includes key columns, included columns and implicit clustered keys. The catalog omits filtered indexes when their predicates are hidden. A candidate does not imply a seek or a cheaper plan. Binding warnings or incomplete expansion suppress suggestions for the query. Review diagnostics before relying on results.

## Query blocks

Analyse a single SELECT and open **Query blocks**. Select a row to inspect its inputs, output columns, source columns, inferred key, outer references and SQL. Parent IDs describe nesting. Input block IDs link each use of a CTE to its definition. Uses count syntactic references. Correlated row estimates apply to one invocation.

The grid describes the query before block rewrites. Input rows follow the FROM clause, filtered rows follow WHERE, and output rows include grouping, DISTINCT and supported TOP limits. Local predicates use the filter estimator. Equality joins assume uniform overlapping values. Group estimates multiply independent distinct counts up to the input size. Missing statistics, recursive references and unsupported expressions can leave estimates blank. Width uses measured variable-length averages when available and declared sizes otherwise. Pages model full 8 KB pages with a 96-byte header and two-byte row slots. They estimate possible storage, not logical reads, a memory grant or an actual spool.

**Rewrite** shows the SQL produced by the block analyser. A single-use CTE or derived table projecting direct columns from one base table can be flattened into a simple outer SELECT with optional inner joins. A comparison on a grouping key can also be copied below a simple GROUP BY while retaining the original predicate. Repeated references, correlation, outer joins, row limits, windows and set operations prevent these rewrites. Remaining boundaries suppress whole-query join ordering and page totals. **Optimised SQL** and **Compare** can still use a supported rewrite. No temporary tables or indexes are created by block analysis.

### Ranking intermediate blocks

In **Query blocks**, select a CTE, derived table, scalar, IN, EXISTS or APPLY block and open **Strategies**. Select a row to see the full SQL. **Comparison → Compare selected strategy** executes the original followed by that alternative. The main SELECT and individual set branches are structural rows. Plans change one intermediate boundary at a time. The full **Materialisation** tab remains a separate option.

- **Inline** uses a direct rewrite or substitutes the CTE at its references where supported. An unchanged SELECT leaves unnesting to SQL Server. The cost assumes each consumer can use its own eligible filter.
- **Preserve** adds `TOP (9223372036854775807)` inside the chosen block. A supported single-consumer filter is copied below TOP. The preview adds no ordering or forced sort. This technique can inhibit unnesting. It guarantees neither storage nor reuse.
- **Heap** loads one local temporary table and scans it for each use.
- **Clustered** also builds a clustered index on eligible output keys.
- **Nonclustered** keeps the heap and builds a covering index with remaining columns included. When there is no consumer key, indexed experiments use the first eligible output column. A missing key or unsupported type can disable an experiment.

Each row estimates the entire query while varying one block. Direct projections pass filters through renamed columns. A TOP or temporary boundary stops that propagation unless the generated query copies the predicate. For two-input inner equality joins, the estimator compares a hash join with repeated covering seeks into eligible single-table blocks, including grouped keys. More complex joins use a scan and hash approximation. Full-sample leading-key statistics take precedence over smaller samples for group counts.

The score adds estimated logical reads, writes, CPU work and sorting in page equivalents. OperatorCost assigns relative weights per 1,024 rows for predicates, scans, seeks, joins, aggregation and inserts. Sort work uses rows × log₂(rows) / 2,048. These are heuristics, not CPU milliseconds. Temporary plans pay once for the load and index build, then for each scan. Nonclustered builds include an estimated eight-byte heap locator per row. Memory is a separate workspace approximation. The model does not predict spills, parallelism, caching, join reordering or every possible index access. Missing estimates and unavailable alternatives have no rank. Equal scores share a rank. Compare the Reads column with actual reads and use the score for ranking only.

### CPU calibration and combined plans

Connect to an idle test server, choose a database and run **CPU calibration → Calibrate CPU**. The calibration uses an isolated non-pooled connection to tempdb. It creates 65,536-row local fixtures and measures the session CPU delta across completed batches. Each workload uses three trials and the median time per 1,024 rows. The app subtracts baseline work to estimate incremental operator cost. One CPU unit corresponds to the measured scan baseline. A missing or nonpositive increment uses the default weight, flagged in the grid. These synthetic profiles approximate CPU time. They cannot predict parallel execution, spills or elapsed time.

Analyse again to use the profile. It stays in memory until you change the connection or close the app. Without a profile, the default cost weights apply and the CPU millisecond column is blank. The temporary storage model estimates data pages, eight-byte heap row locators for covering indexes, tree depth, internal pages, allocation maps, index build reads and writes. Temp KB estimates space during construction. It excludes sort spills, logging and allocation contention.

**Combined plans** varies the eligible blocks together. The search evaluates up to 256 combinations exhaustively. When expanding the next decision would exceed this limit, it keeps the 24 cheapest partial assignments, scoring undecided blocks as open. The UI identifies bounded searches. It shows up to 12 verified SQL previews. Inline leaves a block open to SQL Server's optimiser. Preserve adds a TOP boundary. Staged blocks load in dependency order, reuse temporary tables and clean up in reverse order. The total charges each temporary producer once. Select **Compare combination** to execute the original and selected alternative and view the results on **Comparison**. Analysis alone never executes the previews.

## Temporary tables and CROSS APPLY

**Materialisation** previews an optional alternative for a single SELECT. Analysis does not execute the script. Supported nonrecursive CTEs, derived tables and independent scalar, IN and EXISTS subqueries load into local temporary tables in dependency order. Repeated CTE references share a load. Simple single-consumer comparisons can also filter the load. For eligible CROSS APPLY projections, equality correlations become INNER JOIN conditions and local predicates stay on the right. Review the direct join in **Optimised SQL** or the staged join in **Materialisation**.

The planner proposes one nonunique clustered index per eligible table using the first applicable consumer's equality keys and up to one range key, or a membership or reused output key. It checks the 900-byte key limit. A heap avoids an index build when the only filter already applies during loading. These are candidates to measure. Page estimates describe the data footprint and exclude build and execution I/O.

**Compare materialised** accepts only a generated plan for the analysed SQL. It includes the load, index builds, final query and cleanup. The batch drops tables in reverse order and runs on a dedicated non-pooled connection. It consumes tempdb space and can observe concurrent changes between statements. Avoid using it when a single statement snapshot is required. Correlated scalar subqueries, recursive CTEs, row limits, windows, volatile functions and complex APPLY expressions can prevent generation. The app does not add an artificial TOP or ORDER BY to force an optimisation boundary.

## Parameters and filtered indexes

Expand **Parameters** on the right side of the SQL editor. Enter one assignment per line, then analyse the query again.

```text
@company = 79
@headCompanyRef = NULL
@amount = 12.50
@name = N'O''Neil'
```

Use simple @names, integer or decimal numbers and single-quoted strings. For dates use quoted ISO text. Bare NULL binds as an SQL int with a null value. Quoted 'NULL' is text. The Parameters panel accepts assignments only. Unassigned parameters can use average statistics during analysis. Supply all required values before running **Comparison**.

The SQL editor also accepts leading DECLARE statements for int variables before one SELECT. Each variable can have an integer or NULL default. The application extracts the defaults, applies any overrides from Parameters and binds them on both commands. It never executes the declarations. This can produce a different plan from running the same script with local variables in SSMS. Parameter names are preserved in the SQL preview.

**Filters** and **Joins** show the index predicate and its match status. Select **Show all indexes** to inspect excluded indexes. A filtered index is eligible only when the original query proves its filter for that table occurrence. For example, `WHERE Active = 1 AND Code = @code` can use an index on Code filtered by `Active = 1`. Replacing that literal with `@active` prevents a match even if the supplied value is 1.

The analyser checks direct AND terms, exact literal comparisons, explicit null tests, literal IN lists and selected integer range implications. It handles preserved sides of outer joins conservatively. Unsupported expressions, mixed parameter/literal IN lists and nested query blocks cannot supply a proof. Eligible indexes still compete on cost. Check the SQL Server execution plan before relying on a hint.

**Index recommendations** combines eligible AND predicates for the same table occurrence in one WHERE clause. Tick **Simulate** to try a filtered alternative. With sampling enabled, the app counts matches for combined integer and bit equalities on tables of up to 8,192 rows. Otherwise the size uses estimated subset rows, falling back to full-table sizing when selectivity is unknown. Filtered proposals use uncompressed sizing when a native compression sample is unavailable.

## Seek potential and SARGability

For a selected column with **Yes** seek potential, the index grid estimates matching rows per seek before residual filters. Equality on every unique key column gives at most one match. Leading-key literals use histogram boundary counts or within-step average frequency. Numeric and ISO date ranges sum complete steps and interpolate partial ones. Text supports exact boundaries only because SQL collation determines ordering. Supplied equality parameters use histogram estimates where available. Unassigned equality parameters use average frequency. A single unknown range cutoff assumes a midpoint adjusted for average frequency. Two unknown endpoints use the average interval width assuming uniformly drawn, ordered key ranks. Rows read uses the same estimate or the approximate full index count (marked fallback) when no estimate is available. A dash indicates an unavailable or inapplicable value.

The index grid estimates whether a predicate can supply search bounds on a rowstore index. Analysis uses the parsed predicates and resolved table occurrences. It does not request a plan, run editor SQL or test whether the optimiser would prefer a scan.

- **Yes** indicates a usable leading equality or range. The reason lists the contiguous key prefix. A gap or range stops further key matching.
- **Conditional** indicates that a leading join equality depends on the join order and physical join algorithm.
- **No** indicates a disabled index, missing leading-key predicate or a recognised obstacle such as arithmetic on the key or a leading LIKE wildcard. Included columns cannot supply seek bounds.
- **Unknown** covers incomplete metadata, unproved filtered-index predicates, unsupported index types and uncertain expressions such as disjunctions, conversions and parameterised LIKE patterns.

These are syntactic estimates. Implicit type conversions, collation, computed columns, parameter values and SQL Server rewrites can change the actual access path. Simple aliases pass through to their source columns. Complex expressions and outer joins may remain unknown.

## Join memory and row work

**Join plan** minimises estimated logical pages. For equal page counts it favours the smaller peak hash build, then fewer rows of work (access rows plus the driving rows processed by each join). Remaining ties retain the first candidate in query traversal order. **Est. rows read** counts rows visited by the access path, including repeated probes. **Est. output** counts rows passed to the next step. Branches are already counted in grouped totals.

The hash estimate assumes the accumulated left input builds a serial in-memory hash table. It uses the projected columns and keys still needed for joins. Widths use declared maximum bytes, with a 24-byte placeholder for unbounded types. Each nonempty build costs 8 KiB plus the rounded-up build row count multiplied by the payload width, 16 bytes of entry overhead and 8 bytes for a bucket. Peak means the largest individual build. Concurrent builds, spills, other operators and SQL Server memory grant policies are outside this estimate. A cheaper page plan can still take longer.

## Index statistics

Choose **Details** beside a physical index in **Columns and indexes**, **Filters**, **Filter costs**, **Joins** or **Join plan**. For an intersection or union, open the individual branches. The window uses the analysis snapshot. It shows sample size, update time, modifications, matching histogram steps and leading-key density derived from non-null histogram values. Permissions and server support can limit the available information.

**Row calculation** distinguishes rows visited per seek from join output. **Page calculation** shows the descent, leaf reads, lookup pages and any repeated probes. The Joins grid uses average probes. A specific join plan can use a known source literal instead. A dash indicates an unavailable estimate.

## Index intersections for AND filters

For conditions such as `WHERE a.Region = 3 AND a.Status = 7`, **Filter costs** compares pairs of nonclustered seeks on different leading columns with individual seeks and scans. Each pair appears as one group with two indented inputs. **Rows read** adds both input counts. **Matched rows** estimates how many rows survive the intersection and any predicates available in the two indexes. Only those rows need lookups if the combined columns do not cover the query. Filters that require the lookup can further reduce the final result.

The comparison counts logical page visits and assumes independent column distributions and in-memory matching. It excludes CPU and spills. Each candidate pairs two indexes even when more predicates are present. The generated SQL requests a winning intersection using a single `WITH (INDEX ([IX_Region], [IX_Status]))` hint. SQL Server chooses the individual access operators. Check the actual reads in **Comparison**.

## Index unions for OR filters

For a filter such as `WHERE a.CompanyRef = 103 OR a.AccountRef = 79`, **Filter costs** compares independent index seeks with scans and other available paths. The summary keeps one row per table reference. **Filters**, **Filter costs** and **Join plan** group each union's seeks beneath its total. Indented rows are already included in the total. The estimate assumes independent conditions, so two branches matching 10% each return an estimated 19% after overlap. Lookup costs apply once per distinct qualifying key. Duplicate removal is assumed to fit in memory. CPU, sort spills and hash spills are outside the page model.

This comparison supports one OR group per table occurrence with separately estimable branches on distinct columns. Each branch needs an eligible seek and page statistics. Same-column equality lists use multiple probes on one index. The explicit UNION preview requires a unique clustered key and a supported single-table or inner-join query. It carries the row key through duplicate removal, preserving different rows with identical projected values. If needed it joins the distinct keys back to the clustered index before returning the requested columns.

## Index recommendations

After analysis, open **Index recommendations**. Covering candidates start checked and narrow alternatives start unchecked. **Simulate** rebuilds the filter costs and join plan with all checked indexes on a copy of the catalog. **Used** indicates which candidates the simulated access paths use. A selected index can be unused or tie an existing index. Compare the estimated total with and without it before deciding to keep it.

**Plan comparison** shows both access orders. Grid page counts are per physical table, summed across aliases. Several candidates for one table repeat that table's saving. Use the summary for the whole-query difference. Without a supported join plan, multi-table queries show individual filter access costs only. **Size and SQL** explains the highlighted candidate. **Selected SQL** collects previews for the checked indexes. The app never executes these statements or adds hypothetical hints to the runnable query.

Candidate keys use equality predicates, range bounds, join keys and eligible scan columns. Required output and residual columns become includes unless already stored in the key or implicit clustered locator. The search skips equivalent active nonclustered definitions and flags shared leading keys for review. It considers a bounded set of key orders. Matching leading-key statistics are reused when available. Missing statistics can leave seeks uncosted. Build and maintenance costs, write frequency and the wider workload require separate review.

Sizing follows the [SQL Server nonclustered index sizing model](https://learn.microsoft.com/en-us/sql/relational-databases/databases/estimate-the-size-of-a-nonclustered-index?view=sql-server-ver17). The model assumes an uncompressed single tree with 8,096 usable bytes per page and two-byte slots. The leaf includes the row locator. Nonunique indexes also carry it on upper levels. Included columns stay at the leaf. Upper levels use packed pages and round up until only the root remains. Measured page counts and depth remain authoritative for existing indexes.

**Sample index sizes** is on by default. It adds two source measurements during analysis, each with a five-second command timeout. Compressed indexes can also require temporary index builds as described below. The calculator shows the source of each width and the utilisation in **Size and SQL**.

- SQL Server averages DATALENGTH over up to 8,192 rows, using repeatable page sampling on larger tables. NULL contributes zero payload bytes. MAX values longer than 8,000 bytes use a 24-byte in-row placeholder. Only aggregate widths are returned. Sampling requires SELECT access. Missing samples fall back to half the declared maximum or 24 bytes for MAX.
- Leaf capacity uses the median page utilisation of other enabled, unfiltered nonclustered indexes on the same table with at least eight leaf pages. Partition averages are weighted by page count. The target index never supplies its own density. A single leaf or no eligible peers uses packed capacity. [SQL Server physical statistics in SAMPLED mode](https://learn.microsoft.com/en-us/sql/relational-databases/system-dynamic-management-views/sys-dm-db-index-physical-stats-transact-sql?view=sql-server-ver17) can scan every page of small indexes, so sampling can increase I/O and warm the cache before a comparison.

These measurements approximate the table's current storage patterns. A newly built index may have different density. Off-row storage, partition boundaries, maintenance history and allocation metadata are outside the model.

### ROW and PAGE compression

Choose **Proposed compression** before analysing to simulate NONE (default), ROW or PAGE for proposed indexes. The selected setting is reflected in the SQL preview. Existing indexes use their own partition settings. Clear **Sample index sizes** to disable temporary builds and revert proposals to NONE.

With sampling enabled, eligible compressed nonclustered indexes are profiled on session-local temporary tables in tempdb. This reads source values for the key, includes and clustered locator. Each sample is limited to 32,768 rows and a 16 MiB projected payload budget based on declared widths. Temporary indexes, sorting and other overhead can require additional space. Only aggregates return to the client. No permanent indexes or tables are created. Each sample command has a ten-second timeout.

SQL Server builds the requested index on the sample. Occupied leaf bytes per record include page dictionary and prefix overhead. The estimator uses the measured width, a separate slot allowance and the median utilisation of eligible peers. The first branch level supplies fanout when available. The actual target's page count and density are excluded from its prediction. Sample order, skew, page splits and small samples can affect accuracy. These are storage and logical read estimates. They exclude compression CPU costs.

Mixed partition modes, filtered indexes, MAX or legacy LOB projections, missing permissions or unavailable samples use the ordinary uncompressed width estimate. Missing upper levels use the ordinary branch width. Review **Size and SQL** for fallback information before using a preview.

## Index rows and storage

Approx. rows and Used size sum SQL Server partition statistics by index before joining key and included columns. Filtered indexes have their own counts. Both columns sort numerically. Counts are metadata estimates, unsuitable for enforcing hard table limits.

Used size measures used pages at 8 KiB per page, including index structure, large objects and row overflow. Clustered indexes include table data. It excludes unused reserved space. If permission to read sys.dm_db_partition_stats is denied, the catalog retries with sys.partitions for counts. A dash marks an unavailable value, distinct from zero.

## Grouping and sorting

Under **Plan → Grouping and sorting**, select a row to inspect the chosen index, traversal direction, aggregate and sort. The grid compares access paths for the selected join driver. Page reads rank first, followed by estimated sort comparisons and working memory. The sort estimate uses N × log₂(N) comparisons. Workspace uses estimated row widths and cardinalities, with extra per-group overhead for hashing. Neither metric is an actual memory grant or a prediction of spills, CPU time or elapsed time.

Stream aggregation benefits from contiguous grouping keys in any permutation. A single equality can fix a leading key. Multi-value predicates and ranges cannot do that. ORDER BY requires matching directions or a complete reversal of the remaining index keys. Missing clustered keys participate in the order of nonunique nonclustered indexes. A hash join breaks the ordering assumption. Sorting by an aggregate value still requires ordering the output groups.

**Index recommendations** suggests covering keys and preserves mixed ASC/DESC directions in the script. Toggle candidates to compare aggregate and sort changes. The executable preview uses existing indexes only. It preserves ORDER BY and can request ORDER GROUP or HASH GROUP. SQL Server still chooses physical operators and may introduce sorts.

The model targets regular base-table SELECTs and the supported grouped derived-table pattern below. It skips unsupported grouping expressions, grouping sets, window functions and distinct aggregates. Output cardinality estimates describe the grouping stage before HAVING, TOP or pagination. Sampled statistics and correlations can materially affect these estimates.

## Grouped derived tables in the join plan

For a unique integer key filtered by a literal equality, the planner can follow an inner join into a derived table grouped by that key and one additional column. It compares pushing the equality into the aggregate and probing it with loops against reading the full aggregate for a hash join. It also costs subsequent dimension joins on the remaining grouping column. The generated SQL preserves grouping and joins that can change multiplicity.

The search reorders connected inner equijoins within each supported scope (up to 12 inputs per inner prefix). A simple expanded view can supply the driver key. Its trailing left joins retain their order. Scope labels distinguish repeated tables. Missing statistics and unsupported shapes fall back to the existing query-block analysis.

For R input rows and D distinct values of the remaining key, expected groups are D × (1 − (1 − 1/D)^R), bounded by R and D. This assumes independent uniform draws. Local skew, correlations and residual predicates can substantially change the result. The GROUP BY row shows competing block reads. Its incremental page cost is zero because its inputs are already counted. This models an inline result without temp-table writes, spills, memory or CPU charges. SQL Server may transform the generated query further.

## Relationships

After analysis, open **Relationships** to review foreign keys on simple inner equijoins and potential unique keys on left joins. The analysis uses visible metadata for local base tables in the query and reduced view definitions. It skips security-filtered tables and ambiguous foreign key directions. Only simple integer equality filters on the right input are used in filtered index proposals.

**Check data** issues read-only aggregate queries against the whole relevant tables. Orphan counts exclude nullable key combinations. Duplicate counts show violating key groups and the number of rows beyond one per group. Checks may be expensive and reflect data at check time. Failed checks remove the corresponding script and exclude the proposed change from the simulation. Review all scripts and business rules independently. The application never executes the proposals.

**Potential join savings** reruns view pruning with hypothetical metadata and lists additional removable inputs. It assumes one scan of the narrowest known covering rowstore index per removed alias and shows the minimum known depth for a matching leading column separately. These figures are illustrative. They do not predict actual reads or change generated SQL. The columns requested by the caller affect which joins can be removed.

## Index structure

The Included column labels implicit clustered row locator columns once, omitting any already listed as a key or explicit INCLUDE. The clustered key can differ from the primary key. A heap uses a row identifier instead. The Unique flag reflects the declared index. An equality join on a complete enabled unique key can match at most one row on that side within any applicable filter. A one-to-one relationship requires uniqueness on both sides, and uniqueness alone does not predict the number of matching rows.

Leaf pages sums in_row_data_page_count across partitions for rowstore indexes. These are the in-row pages a complete scan would visit. LOB and overflow reads, partition elimination, caching and read-ahead affect actual I/O. Depth is the maximum partition depth from sys.dm_db_index_physical_stats in LIMITED mode. It counts root through leaf. Intermediate levels exclude both endpoints and are zero when the root is the leaf. A single lookup can visit one page per level, with further reads possible for lookups or ranges. These figures are logical structure measurements. Physical statistics can add work and require additional permissions. Missing values display as a dash.

## Scan vs random seeks

Connect to a SQL Server test instance and open **I/O benchmark**. Select 100, 1,000, 10,000, 100,000 or 1,000,000 target pages. Include smaller sizes runs each size separately. The last two sizes require confirmation. The largest target uses about 7.63 GiB of leaf pages alone. Allow extra space for the tree, shuffled keys, log and sorts. Temporary objects are session-local and dropped when the dedicated connection closes. Grown tempdb files may remain larger. Avoid running on production systems.

Each size uses an integer clustered primary key and a fixed 7,000-byte payload to target one row per leaf page. An independent temporary table holds a shuffled key sequence. A serial forced scan and serial forced nested-loop seeks both aggregate payload checksums. Setup and shuffling are outside server-side timing. Each workload is warmed up, then four timed pairs alternate order. Small tests repeat each query to process at least 10,000 target pages per sample. Results are median milliseconds per full pass. The scaling factor divides median random-seek time by median scan time. A value above one favours the scan.

This measures query workloads in tempdb, including checksum CPU, index traversal, driver table reads and join overhead. The cache is never flushed. The result is specific to this server, workload and current load. It is not a physical disk latency ratio or a universal cost multiplier. Requires SQL Server 2016 or newer for DATEDIFF_BIG.

## Physical storage calibration

Connect to a SQL Server instance on this Windows PC and open **I/O benchmark → Physical storage calibration**. The app checks the SQL Server host before enabling local storage tests. For a remote SQL Server, run the application on that host. The local application data volume is initially selected. Choose a writable folder on the relevant data or log volume to load its most recent profile or run a new calibration.

The x64 Windows reader creates a new temporary file (781.25 MiB), bypasses the Windows file cache and issues overlapped 8 KiB and 64 KiB reads. Four rounds at each queue depth (1, 2, 4, 8, 16, 32) alternate sequential and shuffled passes. Each pass covers the same bytes and checks page markers. Budget about 74 GiB of reads per run including warm-ups. Run while the host is idle. Cancelling stops new submissions, drains outstanding reads and closes the delete-on-close file. SSD caches and storage drivers can still influence the timings.

Each row shows median elapsed milliseconds and three ratios of median pass times. The first two compare random with sequential access for the same block size. The last divides 8 KiB random time by 64 KiB sequential time. A factor above 1 means the random pass took longer. These are measurements for future costing and do not affect the current seek classifications.

A complete run replaces the latest JSON profile in %LOCALAPPDATA%\SqlQueryOptimiser\Calibrations for the SQL Server connection name, host and Windows volume GUID. Keys ignore case and surrounding spaces. Distinct aliases remain separate. Different folders on the same volume share the same profile. The JSON contains timings, factors and a timestamp. No credentials, query text or test files are stored with it. Failed or cancelled runs retain the previous profile.
