using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using RptStudio.Core;
using Xunit;

namespace RptStudio.Tests;

// Charts inserted and edited in RptStudio, from an invented sales design.
public sealed class ChartAuthoringTests
{
    internal static ReportDocument Sales() => ReportDocument.Open(ReportDocument.CreateFromTable("Sales",
        [new("Region", TableColumnType.Text), new("Quarter", TableColumnType.Text), new("Planned", TableColumnType.Decimal),
            new("Actual", TableColumnType.Decimal), new("Forecast", TableColumnType.Decimal)]));

    internal static int Section(ReportDocument doc, string name) => doc.Layout.Sections.ToList().FindIndex(s => s.Name == name);

    internal static NewControl Chart(ReportDocument doc, string type, params string[] values) =>
        new("", Section(doc, "Report header"), "Chart", "SalesChart", new(0, 0, 7200, 4320))
        { Chart = new(type, "Sales.Quarter", values.Select(v => new NewChartValue(v)).ToArray()) };

    internal static LayoutObject Placed(ReportDocument doc) =>
        doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Kind == "Chart");

    [Fact]
    public void AnInsertedChartStoresItsTypeCategoryAndValues()
    {
        var doc = Sales();
        byte[] saved = doc.InsertControl(Chart(doc, "Bar", "Sales.Planned", "Sales.Actual"));
        var reopened = ReportDocument.Open(saved);
        var chart = Placed(reopened).Chart!;
        Assert.Equal("Bar", chart.Type!.Name);
        Assert.Equal(["Sales.Quarter"], chart.Data!.Categories.Select(c => c.Name));
        Assert.Equal(["Sales.Planned", "Sales.Actual"], chart.Data.Values.Select(v => v.Field.Name));
        Assert.All(chart.Data.Values, v => Assert.Equal(0, v.Operation));
        Assert.True(chart.Data.Editable);
        Assert.Equal("Sum of Planned, Sum of Actual / Quarter", chart.Title);
        Assert.Equal("Quarter", chart.CategoryAxis);
        Assert.Equal(1, chart.Template);
        Assert.Equal(new ObjectBounds(0, 0, 7200, 4320), Placed(reopened).Bounds);

        var report = RptParser.Parse(new MemoryStream(saved)).Report!;
        var parsed = Assert.Single(report.Sections.SelectMany(s => s.Objects).OfType<ChartObject>());
        Assert.Equal(["Quarter"], parsed.CategoryFields); // The print model keeps the column name.
        Assert.Equal(ChartKind.Column, parsed.Kind);
        Assert.Equal(0, parsed.ChartIndex);
        Assert.NotEmpty(parsed.Palette);
    }

    // Without a chosen category the chart groups on a text, a date, or else a whole number, and never sums a year when
    // there is an amount. The report lists its fields by name.
    [Theory]
    [InlineData("Year:Integer Amount:Number", "Year", "Amount")]
    [InlineData("Amount:Number Year:Integer", "Year", "Amount")]
    [InlineData("Year:Integer Region:Text Amount:Decimal", "Region", "Amount")]
    [InlineData("AccountId:Integer Region:Text Revenue:Decimal", "Region", "Revenue")]
    [InlineData("AccountId:Integer Revenue:Number", "AccountId", "Revenue")]
    [InlineData("Actual:Number Planned:Number Year:Integer", "Year", "Actual")]
    [InlineData("Planned:Number Actual:Number", "Planned", "Actual")]
    [InlineData("Year:Integer Week:Integer", "Year", "Week")]
    public void ANewChartFindsItsOwnFields(string columns, string category, string value)
    {
        var doc = ReportDocument.Open(ReportDocument.CreateFromTable("Sales", columns.Split(' ').Select(c => c.Split(':'))
            .Select(c => new TableColumn(c[0], Enum.Parse<TableColumnType>(c[1]))).ToArray()));
        doc = ReportDocument.Open(doc.InsertControl(Chart(doc, "Bar") with { Chart = null }));
        var data = Placed(doc).Chart!.Data!;
        Assert.Equal(["Sales." + category], data.Categories.Select(c => c.Name));
        Assert.Equal(["Sales." + value], data.Values.Select(v => v.Field.Name));
    }

    [Fact]
    public void AChartNeedsTwoFields()
    {
        var doc = ReportDocument.Open(ReportDocument.CreateFromTable("Sales", [new("Amount", TableColumnType.Number)]));
        Assert.Equal("A chart needs a field to group on and a number field in this report.",
            Assert.Throws<ArgumentException>(() => doc.InsertControl(Chart(doc, "Bar") with { Chart = null })).Message);
    }

    internal static FormatTarget Expert(ReportDocument doc) => new("", Placed(doc).FormatIndex!.Value) { ChartExpert = true };

    internal static ReportDocument Edit(ReportDocument doc, params (string Key, string Value)[] edits) =>
        ReportDocument.Open(doc.SetObjectFormat(new(Expert(doc), edits.Select(e => new PropertyEdit(e.Key, e.Value)).ToArray())));

    [Fact]
    public void TheChartExpertOffersThePrintedTypesAndTheReportsFields()
    {
        var doc = Sales();
        doc = ReportDocument.Open(doc.InsertControl(Chart(doc, "Bar", "Sales.Planned")));
        var sheet = doc.InspectFormat(Expert(doc)).Properties.ToDictionary(p => p.Key);
        Assert.Equal(["Bar", "Stacked bar", "Percent bar", "Line", "Area", "Pie", "Doughnut"], sheet["ChartType"].Choices!.Select(c => c.Value));
        Assert.Equal("Printed by RptStudio", sheet["ChartPrinting"].Value);
        Assert.Equal(["Sales.Actual", "Sales.Forecast", "Sales.Planned", "Sales.Quarter", "Sales.Region"],
            sheet["ChartCategory"].Choices!.Select(c => c.Value));
        Assert.Equal(["Sales.Actual", "Sales.Forecast", "Sales.Planned"], sheet["ChartValue1"].Choices!.Select(c => c.Value));
        Assert.Equal("None", sheet["ChartValue2"].Value);
        Assert.False(sheet.ContainsKey("ChartSummary2"));
        Assert.Equal("Data", sheet["ChartCategory"].Tab);
    }

    [Fact]
    public void ASavedChartTakesANewTypeSeriesAndCategory()
    {
        var doc = Sales();
        doc = ReportDocument.Open(doc.InsertControl(Chart(doc, "Bar", "Sales.Planned", "Sales.Actual")));
        doc = Edit(doc, ("ChartType", "Line"), ("ChartValue2", "Sales.Forecast"), ("ChartSummary2", "Average"));
        var chart = Placed(doc).Chart!;
        Assert.Equal(("Line", 1, 10), (chart.Type!.Name, chart.StyleCode, chart.Subtype));
        Assert.Equal(["Sales.Planned", "Sales.Forecast"], chart.Data!.Values.Select(v => v.Field.Name));
        Assert.Equal([0, 1], chart.Data.Values.Select(v => (int)v.Operation));
        Assert.Equal("Sum of Planned, Average of Forecast / Quarter", chart.Title);

        doc = Edit(doc, ("ChartCategory", "Sales.Region"), ("ChartValue2", "None"), ("Caption", "Plan by region"));
        chart = Placed(doc).Chart!;
        Assert.Equal(["Sales.Region"], chart.Data!.Categories.Select(c => c.Name));
        Assert.Equal(["Sales.Planned"], chart.Data.Values.Select(v => v.Field.Name));
        Assert.Equal("Plan by region", chart.Title);
        Assert.Equal("Region", chart.CategoryAxis);
        Assert.Equal("Sum of Planned", chart.ValueAxis);
        Assert.False(chart.Appearance!.ShowLegend);

        var parsed = Assert.Single(RptParser.Parse(new MemoryStream(doc.SaveDesign(new()))).Report!
            .Sections.SelectMany(s => s.Objects).OfType<ChartObject>());
        Assert.Equal(["Region"], parsed.CategoryFields);
        Assert.Equal(ChartKind.Line, parsed.Kind);
        Assert.Equal("Planned", parsed.SeriesField);

        // One change can add a second value with its summary, before the sheet lists that summary.
        doc = Edit(doc, ("ChartValue2", "Sales.Actual"), ("ChartSummary2", "Maximum"));
        Assert.Equal([0, 4], Placed(doc).Chart!.Data!.Values.Select(v => (int)v.Operation));
        Assert.Throws<ArgumentException>(() => Edit(doc, ("ChartSummary2", "Median")));
    }

    // Crystal's monthly chart groups on a date by month: RptStudio leaves its data and print to Crystal's layout.
    [SavedOrdersTest]
    public void AChartGroupedByMonthKeepsItsDataAndPrint()
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "SavedOrders.rpt")));
        var chart = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Chart != null);
        var target = new FormatTarget("", chart.FormatIndex!.Value) { ChartExpert = true };
        var sheet = doc.InspectFormat(target).Properties.ToDictionary(p => p.Key);
        Assert.Equal("Printed by the report engine", sheet["ChartPrinting"].Value);
        Assert.False(sheet.ContainsKey("ChartType"));
        Assert.False(sheet.ContainsKey("ChartCategory"));
        Assert.Throws<ArgumentException>(() => doc.SetObjectFormat(new(target, [new PropertyEdit("ChartValue2", "None")])));
    }

    // A chart's condition breaks a date on each day. A Time field has no daily break, so a chart
    // does not group on one; a Date or DateTime field breaks by day.
    [Fact]
    public void ATimeFieldIsNotOfferedToGroupOn()
    {
        Assert.False(NativeChart.Groupable(new(10, 8, 8)));
        Assert.True(NativeChart.Groupable(new(9, 4, 4)));
        Assert.True(NativeChart.Groupable(new(15, 8, 8)));
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TemporalTimes.rpt")));
        var error = Assert.Throws<ArgumentException>(() => doc.InsertControl(new("", Section(doc, "Report header"), "Chart", "Times",
            new(0, 0, 5760, 2880)) { Chart = new("Bar", "customer.since_date", [new("customer.since_date", "Count")]) }));
        Assert.Equal("Choose a database field of this report to group the chart on.", error.Message);
    }

    // Deleting a chart takes its drawing template with it, so the next chart's template is its own.
    [Fact]
    public void DeletingAChartRemovesItsDrawingTemplate()
    {
        var doc = Sales();
        doc = ReportDocument.Open(doc.InsertControl(Chart(doc, "Bar", "Sales.Planned")));
        doc = ReportDocument.Open(doc.InsertControl(new("", Section(doc, "Report footer"), "Chart", "Second", new(0, 0, 5760, 2880))));
        byte[] deleted = doc.DeleteControl(doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "SalesChart").Id);
        using (var root = OpenMcdf.RootStorage.Open(new MemoryStream(deleted)))
            Assert.Equal(["CHART 2l"], root.EnumerateEntries().Select(e => e.Name).Where(n => n.StartsWith("CHART ", StringComparison.Ordinal)));
        var left = ReportDocument.Open(deleted);
        Assert.Equal(2, left.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Second").Chart!.Template);
    }

    // The print reader pairs the k-th chart with the k-th template stream by number. A template
    // stream goes with its chart only when it is the chart's by number and by place.
    [Fact]
    public void ATemplateGoesWithItsChartOnlyWhenItIsItsOwnByNumberAndPlace()
    {
        Assert.Equal(2, ReportDocument.OwnTemplate([1, 2], [2, 1], 1, 2));
        Assert.Null(ReportDocument.OwnTemplate([2, 1], [1, 2], 1, 2));
        Assert.Equal(3, ReportDocument.OwnTemplate([2, 1, 3, 4], [1, 2, 3, 4], 2, 4));
        Assert.Null(ReportDocument.OwnTemplate([1, null], [1, 2], 0, 2));
        Assert.Null(ReportDocument.OwnTemplate([1, 2], [1, 2, 3], 0, 2));
        Assert.Null(ReportDocument.OwnTemplate([1, 1], [1, 1], 0, 2));
        // A stored chart that RptStudio does not place shifts the places: charts 2 and 3 of three.
        Assert.Null(ReportDocument.OwnTemplate([2, 3], [1, 3], 1, 3));
    }

    // With a group selection RptStudio does not draw its chart, and Chart Expert says so.
    [Fact]
    public void ChartExpertSaysAChartIsNotPrintedWithAGroupSelection()
    {
        var doc = Sales();
        doc = ReportDocument.Open(doc.InsertControl(Chart(doc, "Bar", "Sales.Planned", "Sales.Actual")));
        var selection = doc.Layout.Scripts.Single(s => s.Kind == "Group selection");
        doc = ReportDocument.Open(doc.SetScript(new("", selection.Name, "Crystal", "Boolean", "True") { Kind = selection.Kind, Ordinal = selection.Ordinal }));
        Assert.Equal("Not printed with a group selection", doc.InspectFormat(Expert(doc)).Properties.Single(p => p.Key == "ChartPrinting").Value);
        doc = Edit(doc, ("ChartValue2", "None"));
        Assert.Equal("Printed by the report engine", doc.InspectFormat(Expert(doc)).Properties.Single(p => p.Key == "ChartPrinting").Value);
    }

    // A title cleared in the same change as the fields stays cleared.
    [Fact]
    public void ACaptionTypedWithADataEditIsKept()
    {
        var doc = Sales();
        doc = ReportDocument.Open(doc.InsertControl(Chart(doc, "Bar", "Sales.Planned", "Sales.Actual")));
        doc = Edit(doc, ("ValueAxis", "Revenue"));
        var typed = doc;
        doc = Edit(typed, ("ValueAxis", ""), ("ChartValue2", "None"));
        Assert.True(string.IsNullOrEmpty(Placed(doc).Chart!.ValueAxis));
        Assert.Equal(["Sales.Planned"], Placed(doc).Chart!.Data!.Values.Select(v => v.Field.Name));
    }

    // Also when the new value is a field that the report does not list yet: the field is declared
    // first, and the typed caption still stays.
    [Fact]
    public void ACaptionTypedWithANewlyDeclaredFieldIsKept()
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "EmbeddedSingleCounter.rpt")));
        doc = ReportDocument.Open(doc.InsertControl(new("", Section(doc, "Report header"), "Chart", "Counter", new(0, 0, 5760, 2880))));
        doc = Edit(doc, ("ChartValue2", "customer.customer_id"), ("ChartSummary2", "Count"));
        doc = Edit(doc, ("ValueAxis", "Customers"));
        doc = Edit(doc, ("ValueAxis", ""), ("ChartValue1", "customer.sales_rep_id"), ("ChartValue2", "None"));
        Assert.True(string.IsNullOrEmpty(Placed(doc).Chart!.ValueAxis));
        Assert.Equal(["customer.sales_rep_id"], Placed(doc).Chart!.Data!.Values.Select(v => v.Field.Name));
    }

    // A change to a pie may come with axis titles typed before the switch, and a second summary
    // typed before the second value was taken away.
    [Fact]
    public void AChartExpertChangeAppliesItsTitlesBeforeTheNewType()
    {
        var doc = Sales();
        doc = ReportDocument.Open(doc.InsertControl(Chart(doc, "Bar", "Sales.Planned", "Sales.Actual")));
        doc = Edit(doc, ("ChartType", "Pie"), ("CategoryAxis", "Quarters"), ("ChartSummary2", "Average"), ("ChartValue2", "None"));
        var chart = Placed(doc).Chart!;
        Assert.Equal(("Pie", "Quarters"), (chart.Type!.Name, chart.CategoryAxis));
        Assert.Equal(["Sales.Planned"], chart.Data!.Values.Select(v => v.Field.Name));
    }

    [Fact]
    public void AChartsOwnCaptionsSurviveADataEdit()
    {
        var doc = Sales();
        doc = ReportDocument.Open(doc.InsertControl(Chart(doc, "Bar", "Sales.Planned")));
        doc = Edit(doc, ("CategoryAxis", "Period"));
        doc = Edit(doc, ("ChartCategory", "Sales.Region"));
        var chart = Placed(doc).Chart!;
        Assert.Equal("Period", chart.CategoryAxis);
        Assert.Equal("Sum of Planned / Region", chart.Title);
    }

    [Fact]
    public void APieAndABarSwapTheirStoredOptions()
    {
        var doc = Sales();
        doc = ReportDocument.Open(doc.InsertControl(Chart(doc, "Bar", "Sales.Planned")));
        doc = Edit(doc, ("ChartType", "Pie"));
        var pie = Placed(doc).Chart!;
        Assert.Equal(("Pie", 3, 30), (pie.Type!.Name, pie.StyleCode, pie.Subtype));
        Assert.True(pie.Appearance!.ShowLegend);
        doc = Edit(doc, ("ChartType", "Area"));
        var area = Placed(doc).Chart!;
        Assert.Equal(("Area", 2, 20), (area.Type!.Name, area.StyleCode, area.Subtype));
        Assert.False(area.Appearance!.ShowLegend);
        Assert.Equal(1, area.Template);
    }
}
