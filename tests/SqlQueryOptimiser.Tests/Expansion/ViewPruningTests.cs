using SqlQueryOptimiser.Core;
using SqlQueryOptimiser.Core.Analysis;
using SqlQueryOptimiser.Infrastructure;
using SqlQueryOptimiser.ViewModels;

namespace SqlQueryOptimiser.Tests;

public class ViewPruningTests : IObjectCatalog
{
    private readonly Dictionary<string,ObjectMetadata> objects = new();
    private const string Sql = "SELECT h.Id,h.total FROM (SELECT v.Id,SUM(v.Amount) total FROM V v GROUP BY v.Id) h";
    private const string ParentJoin = "CREATE VIEW V AS SELECT p.Id,f.Amount,p.Title FROM Facts f JOIN Parents p ON p.Id=f.ParentId";
    private static IndexMetadata Key(string name, string col, string? filter = null) =>
        new(name,"NONCLUSTERED",true,[new(col)],[],filter,false);

    public ViewPruningTests()
    {
        objects["Parents"] = new(new("Parents"), ObjectKind.Table,
            [new("Id","int",false),new("Title","varchar(20)",false)], [Key("PK","Id")], null, 4);
        objects["Facts"] = new(new("Facts"), ObjectKind.Table,
            [new("ParentId","int",false),new("Amount","int",false)],[],null,20)
        {
            ForeignKeys = [new("FK_Facts",new("Parents"),[new("ParentId","Id")],true,false)]
        };
        objects["Extra"] = new(new("Extra"), ObjectKind.Table,
            [new("Id","int",false),new("Enabled","bit",false),new("Title","varchar(20)",false)],
            [Key("UX","Id","([Enabled]=(1))")],null,5);
    }

    public Task<ObjectMetadata?> FindAsync(ObjectName name, CancellationToken cancellationToken = default) =>
        Task.FromResult(objects.GetValueOrDefault(name.Name));

    private async Task<ExpandedQuery> Expand(string view, string sql = Sql)
    {
        objects["V"] = new(new("V"),ObjectKind.View,[],[],view,null);
        var parsed = new ScriptDomQueryParser().Parse(sql);
        var expanded = await new ScriptDomQueryExpander(this).ExpandAsync(parsed.Query!);
        Assert.Empty(new ScriptDomQueryParser().Parse(expanded.ExpandedSql).Diagnostics);
        return expanded;
    }

    [Theory]
    [InlineData(ParentJoin)]
    [InlineData("CREATE VIEW V AS SELECT p.Id,f.Amount,p.Title FROM Parents p JOIN Facts f ON p.Id=f.ParentId")]
    public async Task TrustedJoinSubstitutesForeignKeyAndPreservesOutputLabel(string view)
    {
        var result = await Expand(view);
        Assert.Contains("[f].[ParentId] AS [Id]",result.ExpandedSql);
        Assert.DoesNotContain("Parents",result.ExpandedSql);
        Assert.DoesNotContain("Title",result.ExpandedSql);
        Assert.Equal("Facts", Assert.Single(result.UnderlyingTables).Name.Name);
        Assert.Contains("FK_Facts",Assert.Single(result.ViewJoins).Reason);
        var analysis = new ScriptDomDependencyAnalyser().Analyse(result);
        Assert.Empty(analysis.Diagnostics);
        Assert.Contains(Assert.Single(analysis.Dependencies).Columns,c=>c.Name=="ParentId");
    }

    [Theory]
    [InlineData("nullable")]
    [InlineData("untrusted")]
    [InlineData("disabled")]
    [InlineData("security")]
    [InlineData("predicate")]
    [InlineData("missing")]
    public async Task CannotAssumeEveryParentExists(string obstacle)
    {
        var facts = objects["Facts"];
        var fk = facts.ForeignKeys.Single();
        objects["Facts"] = facts with
        {
            Columns = [new("ParentId","int",obstacle=="nullable"),new("Amount","int",false)],
            ForeignKeys = obstacle=="missing" ? [] : [fk with { Trusted=obstacle!="untrusted",Disabled=obstacle=="disabled" }]
        };
        objects["Parents"] = objects["Parents"] with { HasSecurityPolicy=obstacle=="security" };
        var result = await Expand(ParentJoin + (obstacle=="predicate" ? " AND p.Id>1" : ""));
        Assert.Contains("JOIN Parents",result.ExpandedSql);
        Assert.Equal("Retained",Assert.Single(result.ViewJoins).Decision);
    }

    [Theory]
    [InlineData(" AND e.Enabled=1",true)]
    [InlineData(" AND e.Enabled=0",false)]
    [InlineData("",false)]
    [InlineData(" OR e.Enabled=1",false)]
    public async Task FilteredUniqueKeyRequiresProofInsideJoin(string filter,bool removed)
    {
        var result = await Expand("CREATE VIEW V AS SELECT f.ParentId Id,f.Amount,e.Title FROM Facts f LEFT JOIN Extra e ON e.Id=f.ParentId"+filter);
        Assert.Equal(removed,!result.ExpandedSql.Contains("LEFT JOIN"));
        Assert.Equal(removed ? "Removed":"Retained",Assert.Single(result.ViewJoins).Decision);
    }

    [Fact]
    public async Task RetainsMultiplicityAndRemovesUnusedNonTailJoin()
    {
        var result = await Expand("""
            CREATE VIEW V AS SELECT f.ParentId Id,f.Amount,e.Title FROM Facts f
            LEFT JOIN Parents p ON p.Id=f.ParentId
            LEFT JOIN Extra e ON e.Id=f.ParentId
            """);
        Assert.DoesNotContain("Parents",result.ExpandedSql);
        Assert.Contains("LEFT JOIN Extra",result.ExpandedSql);
        Assert.Equal(2,result.ViewJoins.Count);
        var vm = new QueryBlocksViewModel();
        vm.Load(result.Blocks,result.ViewJoins);
        Assert.Equal(result.ViewJoins,vm.ViewJoins);
        vm.Load(null);
        Assert.Empty(vm.ViewJoins);
    }

    [Fact]
    public async Task RecursesThroughViewInsideCteAndRetainsInternalPredicates()
    {
        objects["W"] = new(new("W"),ObjectKind.View,[],[],
            "CREATE VIEW W AS SELECT f.ParentId Id,f.Amount,p.Title FROM Facts f LEFT JOIN Parents p ON p.Id=f.ParentId WHERE f.Amount>0",null);
        var result = await Expand("CREATE VIEW V AS SELECT w.Id,w.Amount,w.Title FROM W w",
            "WITH agg AS (SELECT v.Id,SUM(v.Amount) n FROM V v GROUP BY v.Id) SELECT * FROM agg");
        Assert.DoesNotContain("Title",result.ExpandedSql);
        Assert.DoesNotContain("Parents",result.ExpandedSql);
        Assert.Contains("f.Amount>0",result.ExpandedSql);
        Assert.Single(result.UnderlyingTables);
    }

    [Fact]
    public async Task SiblingDerivedTableUsesItsOwnAliases()
    {
        var result = await Expand(ParentJoin, """
            SELECT v.Amount,d.Title FROM V v
            JOIN (SELECT v.Id,v.Title FROM Parents v) d ON d.Id=v.Id
            """);
        Assert.Contains("SELECT v.Amount,d.Title FROM",result.ExpandedSql);
        Assert.DoesNotContain("p.Title",result.ExpandedSql);
        Assert.Contains("v.Title",result.ExpandedSql);
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public async Task ProjectionAndPredicatesKeepRequiredJoins()
    {
        var result = await Expand(ParentJoin+" WHERE p.Title='valid'");
        Assert.Contains("JOIN Parents",result.ExpandedSql);
        Assert.Contains("p.Title='valid'",result.ExpandedSql);
    }

    [Theory]
    [InlineData("p.Id=p.Id",true,true)]
    [InlineData("p.Id=1",false,true)]
    [InlineData("p.Id=1 AND f.Amount=2",false,true)]
    [InlineData("p.Id=f.ParentId",false,false)]
    public async Task ReportsSelfComparisonsAndDisconnectedInputs(string condition,bool same,bool disconnected)
    {
        var result = await Expand(ParentJoin,$"SELECT f.Amount FROM Facts f JOIN Parents p ON {condition}");
        Assert.Equal(same,result.Diagnostics.Any(d=>d.Message.Contains("Self-comparison")));
        Assert.Equal(disconnected,result.Diagnostics.Any(d=>d.Message.Contains("Cartesian")));
    }
}
