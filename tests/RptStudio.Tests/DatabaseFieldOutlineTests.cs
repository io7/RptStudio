using RptStudio.Core;
using RptStudio.VisualStudio;
using Xunit;

namespace RptStudio.Tests;

public sealed class DatabaseFieldOutlineTests
{
    private static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));

    [Fact]
    public void GroupsByTableAndPreservesExactQualifiedNamesWithSpacesPeriodsAndSameSuffix()
    {
        var sources = new[]
        {
            "supplier.name",
            "product.name",
            "Sales Orders.Order Date",
            "Sales Orders.Order Total",
            "dbo.Orders.Name",
            "dbo.Orders.Order.Number",
            "Salg 'Øst'.År",
            "BareField",
            "product.name"
        };

        var model = DatabaseFieldOutline.Build(sources);

        Assert.Equal(8, model.TotalCount);
        Assert.Equal(new[] { "dbo.Orders", "dbo.Orders.Order", "product", "Sales Orders", "Salg 'Øst'", "supplier" },
            model.Tables.Select(t => t.Name).ToArray());

        var sales = Assert.Single(model.Tables, t => t.Name == "Sales Orders");
        Assert.Equal(new[] { ("Order Date", "Sales Orders.Order Date"), ("Order Total", "Sales Orders.Order Total") },
            sales.Fields.Select(f => (f.DisplayName, f.Source)).ToArray());

        var product = Assert.Single(model.Tables, t => t.Name == "product");
        var supplier = Assert.Single(model.Tables, t => t.Name == "supplier");
        var dbo = Assert.Single(model.Tables, t => t.Name == "dbo.Orders");
        Assert.Equal("product.name", Assert.Single(product.Fields).Source);
        Assert.Equal("name", Assert.Single(product.Fields).DisplayName);
        Assert.Equal("supplier.name", Assert.Single(supplier.Fields).Source);
        Assert.Equal("name", Assert.Single(supplier.Fields).DisplayName);
        Assert.Equal("dbo.Orders.Name", Assert.Single(dbo.Fields).Source);
        Assert.Equal("Name", Assert.Single(dbo.Fields).DisplayName);

        var dotted = Assert.Single(model.Tables, t => t.Name == "dbo.Orders.Order");
        Assert.Equal("dbo.Orders.Order.Number", Assert.Single(dotted.Fields).Source);
        Assert.Equal("Number", Assert.Single(dotted.Fields).DisplayName);

        var ungrouped = Assert.Single(model.Ungrouped);
        Assert.Equal("BareField", ungrouped.Source);
        Assert.Equal("BareField", ungrouped.DisplayName);

        Assert.NotEqual(
            DatabaseFieldOutline.FieldAutomationId("product.name"),
            DatabaseFieldOutline.FieldAutomationId("supplier.name"));
    }

    [Fact]
    public void FindChoiceIndexMatchesExactOrdinaryDatabaseFieldOnlyAndNeverGuessesBySuffix()
    {
        var choices = new (string? Kind, string Source)[]
        {
            (null, "product.name"),
            (null, "supplier.name"),
            (null, "Sales Orders.Order Date"),
            (null, "dbo.Orders.Name"),
            ("Database picture", "product.image"),
            ("Formula", "@Balance"),
            ("Running total", "#RTBalance"),
            ("Parameter", "?Region"),
        };

        Assert.Equal(0, DatabaseFieldOutline.FindChoiceIndex(choices, "product.name"));
        Assert.Equal(1, DatabaseFieldOutline.FindChoiceIndex(choices, "supplier.name"));
        Assert.Equal(2, DatabaseFieldOutline.FindChoiceIndex(choices, "Sales Orders.Order Date"));
        Assert.Equal(3, DatabaseFieldOutline.FindChoiceIndex(choices, "dbo.Orders.Name"));

        // Never guess by suffix, case mismatch, or non-ordinary report/picture fields.
        Assert.Equal(-1, DatabaseFieldOutline.FindChoiceIndex(choices, "name"));
        Assert.Equal(-1, DatabaseFieldOutline.FindChoiceIndex(choices, "Name"));
        Assert.Equal(-1, DatabaseFieldOutline.FindChoiceIndex(choices, "Orders.Name"));
        Assert.Equal(-1, DatabaseFieldOutline.FindChoiceIndex(choices, "SUPPLIER.NAME"));
        Assert.Equal(-1, DatabaseFieldOutline.FindChoiceIndex(choices, "product.image"));
        Assert.Equal(-1, DatabaseFieldOutline.FindChoiceIndex(choices, "@Balance"));
        Assert.Equal(-1, DatabaseFieldOutline.FindChoiceIndex(choices, "#RTBalance"));
        Assert.Equal(-1, DatabaseFieldOutline.FindChoiceIndex(choices, "?Region"));
        Assert.Equal(-1, DatabaseFieldOutline.FindChoiceIndex(choices, ""));
        Assert.Equal(-1, DatabaseFieldOutline.FindChoiceIndex(choices, null));
    }

    [Fact]
    public void CanShowHidesOutlineInLegacyUnsupportedDisabledPreviewOrEmptyModes()
    {
        var fields = new[] { "product.name" };
        Assert.True(DatabaseFieldOutline.CanShow(isReadOnly: false, showingPreview: false, isLegacyArchive: false, canInsertAnySection: true, fields));
        Assert.False(DatabaseFieldOutline.CanShow(isReadOnly: true, showingPreview: false, isLegacyArchive: false, canInsertAnySection: true, fields));
        Assert.False(DatabaseFieldOutline.CanShow(isReadOnly: false, showingPreview: true, isLegacyArchive: false, canInsertAnySection: true, fields));
        Assert.False(DatabaseFieldOutline.CanShow(isReadOnly: false, showingPreview: false, isLegacyArchive: true, canInsertAnySection: true, fields));
        Assert.False(DatabaseFieldOutline.CanShow(isReadOnly: false, showingPreview: false, isLegacyArchive: false, canInsertAnySection: false, fields));
        Assert.False(DatabaseFieldOutline.CanShow(isReadOnly: false, showingPreview: false, isLegacyArchive: false, canInsertAnySection: true, Array.Empty<string>()));
        Assert.False(DatabaseFieldOutline.CanShow(isReadOnly: false, showingPreview: false, isLegacyArchive: false, canInsertAnySection: true, null));
    }

    [Fact]
    public void RealFixturesExposeExpectedTablesSubreportScopesAndUnsupportedReports()
    {
        var catalog = ReportDocument.Open(Fixture("ProductCatalog.rpt")).Layout;
        Assert.True(DatabaseFieldOutline.CanShow(false, false, catalog.LegacyArchive != null, catalog.Sections.Any(s => s.CanInsert), catalog.DatabaseFields.ToArray()));
        var catalogModel = DatabaseFieldOutline.Build(catalog.DatabaseFields.ToArray());
        var productTable = Assert.Single(catalogModel.Tables, t => t.Name == "product");
        var supplierTable = Assert.Single(catalogModel.Tables, t => t.Name == "supplier");
        Assert.Contains(productTable.Fields, f => f.DisplayName == "name" && f.Source == "product.name");
        Assert.Contains(supplierTable.Fields, f => f.DisplayName == "name" && f.Source == "supplier.name");
        Assert.DoesNotContain(productTable.Fields, f => f.Source == "product.image");

        var linked = ReportDocument.Open(Fixture("LinkedSubreport.rpt")).Layout;
        Assert.True(DatabaseFieldOutline.CanShow(false, false, linked.LegacyArchive != null, linked.Sections.Any(s => s.CanInsert), linked.DatabaseFields.ToArray()));
        var linkedChild = Assert.Single(linked.Subreports).Layout;
        Assert.True(DatabaseFieldOutline.CanShow(false, false, linkedChild.LegacyArchive != null, linkedChild.Sections.Any(s => s.CanInsert), linkedChild.DatabaseFields.ToArray()));

        var legacy = ReportDocument.Open(Fixture("LegacyFields.rpt")).Layout;
        Assert.False(DatabaseFieldOutline.CanShow(false, false, legacy.LegacyArchive != null, legacy.Sections.Any(s => s.CanInsert), legacy.DatabaseFields.ToArray()));

        var blank = ReportDocument.Open(ReportDocument.CreateBlank()).Layout;
        Assert.False(DatabaseFieldOutline.CanShow(false, false, blank.LegacyArchive != null, blank.Sections.Any(s => s.CanInsert), blank.DatabaseFields.ToArray()));
    }
}
