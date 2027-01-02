using System.Transactions;
using SqlQueryOptimiser.Core;
using SqlQueryOptimiser.Core.Analysis;
using SqlQueryOptimiser.Infrastructure;
using SqlQueryOptimiser.ViewModels;

namespace SqlQueryOptimiser.Tests;

// The transaction holds tempdb schema locks while the catalog reads multiple index trees.
[CollectionDefinition("Compression fixtures", DisableParallelization = true)]
public class CompressionFixtures { }
