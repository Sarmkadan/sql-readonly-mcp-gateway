using System.Globalization;

namespace SqlReadonlyMcpGateway.Tests;

/// <summary>Disables parallel execution for tests that change the process-wide default culture.</summary>
[CollectionDefinition("culture", DisableParallelization = true)]
public sealed class CultureTestGroup
{
}

/// <summary>
/// Pins that keyword matching, catalog lookup, result rendering and cost text do not depend on the current culture.
/// Turkish (dotless and dotted i), German (decimal comma) and Arabic (non-Latin digits in some formats) are used
/// because they break culture-sensitive casing and number formatting.
/// </summary>
[Collection("culture")]
public sealed class CultureInvarianceTests : IDisposable
{
    private readonly TestDatabase _db = new();

    public void Dispose() => _db.Dispose();

    [Theory]
    [InlineData("tr-TR")]
    [InlineData("de-DE")]
    [InlineData("ar-SA")]
    public Task Keywords_match_regardless_of_culture(string culture) => WithCulture(culture, () =>
    {
        var policy = PolicyWith(("main", "users"), ("main", "INFO"));

        Assert.False(StatementGuard.Check("select 1; drop table x", policy).Allowed);
        Assert.False(StatementGuard.Check("SELECT 1 FROM users WHERE 1=1; INSERT INTO users VALUES (1)", policy).Allowed);

        var insert = StatementGuard.Check("select id from users where 1 = 1 and insert", policy);
        Assert.False(insert.Allowed);
        Assert.Contains("'INSERT'", insert.Reason, StringComparison.Ordinal);

        var delete = StatementGuard.Check("select id from users where 1 = 1 and delete", policy);
        Assert.False(delete.Allowed);
        Assert.Contains("'DELETE'", delete.Reason, StringComparison.Ordinal);

        Assert.True(StatementGuard.Check("select id from users", policy).Allowed);
        Assert.True(StatementGuard.Check("SELECT ID FROM USERS WHERE ID = 1", policy).Allowed);

        var catalog = new SchemaCatalog([new ColumnInfo("main", "INFO", "ID", "INTEGER", null)]);
        Assert.True(StatementGuard.Check("select id from info", policy, catalog).Allowed);
        Assert.True(StatementGuard.Check("SELECT ID FROM INFO", policy, catalog).Allowed);

        return Task.CompletedTask;
    });

    [Theory]
    [InlineData("tr-TR")]
    [InlineData("de-DE")]
    [InlineData("ar-SA")]
    public Task Catalog_lookup_is_culture_invariant(string culture) => WithCulture(culture, () =>
    {
        var catalog = new SchemaCatalog(
        [
            new ColumnInfo("main", "users", "id", "INTEGER", null),
            new ColumnInfo("main", "users", "email", "TEXT", null),
            new ColumnInfo("main", "ıtem", "ıd", "INTEGER", null),
            new ColumnInfo("main", "İtem", "İd", "INTEGER", null),
            new ColumnInfo("main", "straße", "größe", "INTEGER", null),
        ]);

        var policy = PolicyWith(("main", "users"), ("main", "ıtem"), ("main", "İtem"), ("main", "straße"));

        Assert.Equal(["id", "email"], catalog.ColumnsOf("MAIN", "USERS").Select(c => c.Column));

        // Documented behaviour: .NET invariant casing leaves dotless ı (U+0131) and dotted İ (U+0130) and ß unchanged
        // by ToUpperInvariant, so each names only its own spelling. ITEM does not find ıtem, and STRASSE does not find straße.
        Assert.Equal(["ıd"], catalog.ColumnsOf("main", "ıtem").Select(c => c.Column));
        Assert.Empty(catalog.ColumnsOf("main", "ITEM"));
        Assert.Equal(["İd"], catalog.ColumnsOf("main", "İTEM").Select(c => c.Column));
        Assert.Empty(catalog.ColumnsOf("main", "STRASSE"));
        Assert.Equal(["größe"], catalog.ColumnsOf("main", "STRAßE").Select(c => c.Column));

        // The catalog and SqlPolicy.Eq must agree on which spellings name the same table.
        foreach (var candidate in new[] { "USERS", "ITEM", "ıtem", "İTEM", "İtem", "STRASSE", "straße", "STRAßE", "Straße" })
        {
            var inPolicy = policy.FindTable("main", candidate) is not null;
            var inCatalog = catalog.ColumnsOf("main", candidate).Count > 0;
            Assert.True(inPolicy == inCatalog, $"Disagreement for '{candidate}': policy={inPolicy}, catalog={inCatalog}");
        }

        return Task.CompletedTask;
    });

    [Theory]
    [InlineData("tr-TR")]
    [InlineData("de-DE")]
    [InlineData("ar-SA")]
    public Task Result_rendering_ignores_culture(string culture) => WithCulture(culture, () =>
    {
        var result = new QueryResult(
            ["n", "d", "t", "dto"],
            [new object?[] { 1234.5d, 0.1m, new DateTime(2026, 3, 4, 5, 6, 7), new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero) }],
            RowLimitHit: false,
            MaxRows: 10);

        var lines = ResultShaper.Shape(result, ResultFormat.Csv, 1000).Split('\n');

        Assert.Equal("1234.5,0.1,2026-03-04T05:06:07.0000000,2026-03-04T05:06:07.0000000+00:00", lines[1]);
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData("tr-TR")]
    [InlineData("de-DE")]
    [InlineData("ar-SA")]
    public Task Cost_text_is_invariant(string culture) => WithCulture(culture, async () =>
    {
        var (policies, service, audit) = _db.CreateService();
        using (policies)
        using (service)
        using (audit)
        {
            var text = await service.ExplainQueryAsync("SELECT id FROM orders WHERE id = 3");
            Assert.Matches("^Estimated cost: [0-9]+(\\.[0-9]{1,2})? \\(", text);
        }

        // SQLite costs are whole numbers, so a fractional cost is supplied to make a decimal-comma leak visible.
        var stub = new FractionalCostAdapter();
        var fracPolicies = new PolicyProvider(_db.PolicyPath, watch: false);
        var fracAudit = new JsonlAuditSink(_db.AuditPath);
        using (fracPolicies)
        using (fracAudit)
        using (var fracService = new GatewayService(fracPolicies, fracAudit, _ => stub))
        {
            var text = await fracService.ExplainQueryAsync("SELECT id FROM orders WHERE id = 3");
            Assert.StartsWith("Estimated cost: 1234.5 (", text, StringComparison.Ordinal);
        }
    });

    [Theory]
    [InlineData("tr-TR")]
    [InlineData("de-DE")]
    [InlineData("ar-SA")]
    public Task Fuzzy_normalise_turkish_i(string culture) => WithCulture(culture, () =>
    {
        Assert.Equal("city id", FuzzyMatcher.Normalize("CITY_ID"));
        return Task.CompletedTask;
    });

    private static SqlPolicy PolicyWith(params (string Schema, string Table)[] tables)
    {
        var policy = new SqlPolicy { Dialect = SqlDialect.Sqlite };
        foreach (var group in tables.GroupBy(t => t.Schema))
        {
            policy.Schemas.Add(new SchemaRule
            {
                Name = group.Key,
                Tables = group.Select(t => new TableRule { Name = t.Table }).ToList(),
            });
        }

        return policy;
    }

    /// <summary>Runs <paramref name="body"/> with the given culture as current and default, then restores the previous ones.</summary>
    private static async Task WithCulture(string name, Func<Task> body)
    {
        var culture = new CultureInfo(name);
        var previousCurrent = CultureInfo.CurrentCulture;
        var previousUi = CultureInfo.CurrentUICulture;
        var previousDefault = CultureInfo.DefaultThreadCurrentCulture;
        var previousDefaultUi = CultureInfo.DefaultThreadCurrentUICulture;
        try
        {
            CultureInfo.DefaultThreadCurrentCulture = culture;
            CultureInfo.DefaultThreadCurrentUICulture = culture;
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = culture;
            await body();
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCurrent;
            CultureInfo.CurrentUICulture = previousUi;
            CultureInfo.DefaultThreadCurrentCulture = previousDefault;
            CultureInfo.DefaultThreadCurrentUICulture = previousDefaultUi;
        }
    }

    /// <summary>Delegates to the SQLite adapter but reports a fractional plan cost.</summary>
    private sealed class FractionalCostAdapter : IDialectAdapter
    {
        private readonly SqliteDialectAdapter _inner = new();

        public SqlDialect Dialect => _inner.Dialect;

        public Task<ReadOnlySession> OpenReadOnlyAsync(string connectionString, int timeoutSeconds, CancellationToken cancellationToken) =>
            _inner.OpenReadOnlyAsync(connectionString, timeoutSeconds, cancellationToken);

        public Task<IReadOnlyList<ColumnInfo>> LoadCatalogAsync(ReadOnlySession session, CancellationToken cancellationToken) =>
            _inner.LoadCatalogAsync(session, cancellationToken);

        public Task<QueryPlan> ExplainAsync(ReadOnlySession session, string sql, CancellationToken cancellationToken) =>
            Task.FromResult(new QueryPlan(1234.5, "SEARCH orders USING INTEGER PRIMARY KEY"));

        public string QuoteIdentifier(string identifier) => _inner.QuoteIdentifier(identifier);

        public string BuildSampleQuery(string schema, string table, IReadOnlyList<string> columns, int rows) =>
            _inner.BuildSampleQuery(schema, table, columns, rows);

        public string? WrapWithLimit(string sql, int maxRows) => _inner.WrapWithLimit(sql, maxRows);
    }
}
