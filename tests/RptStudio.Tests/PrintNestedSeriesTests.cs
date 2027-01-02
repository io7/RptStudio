using System.Data;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class PrintNestedSeriesTests
{
    private static IReadOnlyList<PrintNestedSeries.Category>? Read(ReportDefinition report, DataTable rows, string field) =>
        PrintNestedSeries.Read(report, rows, field, Enumerable.Range(0, rows.Rows.Count));

    private static (ReportDefinition Report, DataTable Rows) Example(bool description = true)
    {
        var report = new ReportDefinition
        {
            Groups =
            [
                new() { TableName = "sales", FieldName = description ? "id" : "region",
                    TopN = new() { Count = 2, TableName = "sales", FieldName = "score" } },
                new() { Level = 1, TableName = "sales", FieldName = "posted", Condition = GroupCondition.Monthly },
                new() { Level = 2, TableName = "sales", FieldName = "item" }
            ]
        };
        var rows = new DataTable();
        void Field(string name, Type type)
        {
            report.Fields.Add(new DatabaseField { TableName = "sales", Name = name, ColumnName = name, DataType = type.Name });
            rows.Columns.Add("sales." + name, type);
        }
        Field("id", typeof(int));
        Field("region", typeof(string));
        Field("posted", typeof(DateTime));
        Field("amount", typeof(decimal));
        Field("item", typeof(string));
        Field("score", typeof(int));
        if (description)
            PrintGroupNames.BindDescriptions(report, new ReportLayout(1000, [])
            {
                Groups = [new LayoutGroup("g", "sales.id", "Ascending", false, 0) { CaptionField = "sales.region" }]
            });
        rows.Columns.Add(RdlConverter.TopNRankField(0), typeof(int));
        rows.Rows.Add(1, "East", new DateTime(2026, 1, 1), 40m, "a", 3, 2);
        rows.Rows.Add(2, "West", new DateTime(2026, 1, 31), 2.5m, "b", 2, 1);
        rows.Rows.Add(3, "North", new DateTime(2025, 8, 1), 500m, "c", 1, 3);
        rows.Rows.Add(2, "West", new DateTime(2025, 12, 10), 7m, "a", 2, 1);
        rows.Rows.Add(2, "West", new DateTime(2026, 1, 31), 2.5m, "b", 2, 1);
        rows.Rows.Add(2, "West", new DateTime(2026, 1, 3), -1m, "a", 2, 1);
        return (report, rows);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RankOrdersCategoriesAndMonthsRestartForEachCategory(bool description)
    {
        var (report, rows) = Example(description);
        var categories = Read(report, rows, "sales.amount");
        Assert.NotNull(categories);
        Assert.Equal(2, categories.Count);
        Assert.Equal("West", categories[0].Label);
        Assert.Equal(new[] { (new DateTime(2025, 12, 10), 7m), (new DateTime(2026, 1, 31), 4m) }, categories[0].Points);
        Assert.Equal("East", categories[1].Label);
        Assert.Equal((new DateTime(2026, 1, 1), 40m), Assert.Single(categories[1].Points));
    }

    [Fact]
    public void SharedDescriptionsDoNotCombineRanks()
    {
        var (report, rows) = Example();
        rows.Rows[0]["sales.region"] = "West";
        var categories = Read(report, rows, "sales.amount");
        Assert.NotNull(categories);
        Assert.Equal(new[] { "West", "West" }, categories.Select(c => c.Label));
    }

    [Fact]
    public void DoesNotSubstituteTheKeyForAnUnavailableDescription()
    {
        var (report, rows) = Example(description: false);
        PrintGroupNames.BindDescriptions(report, new ReportLayout(1000, [])
        {
            Groups = [new LayoutGroup("g", "sales.region", "Ascending", false, 0) { CaptionField = "sales.item" }]
        });
        rows.Columns.Remove("sales.item");
        Assert.Null(Read(report, rows, "sales.amount"));
    }

    [Fact]
    public void RequiresVerifiedFieldsAndRanks()
    {
        var (report, rows) = Example();
        rows.Columns.Add("amount", typeof(decimal), "100");
        Assert.Null(Read(report, rows, "amount"));
        Assert.Null(Read(report, rows, "other.amount"));
        string rank = RdlConverter.TopNRankField(0);
        rows.Rows[0][rank] = 1;
        Assert.Null(Read(report, rows, "sales.amount"));
        rows.Rows[0][rank] = 3;
        Assert.Null(Read(report, rows, "sales.amount"));
        rows.Rows[0][rank] = DBNull.Value;
        Assert.Null(Read(report, rows, "sales.amount"));
        rows.Columns.Remove(rank);
        Assert.Null(Read(report, rows, "sales.amount"));
    }

    [Fact]
    public void DeclinesConflictingCaptionsAndNonpositiveOrOverflowingMonths()
    {
        var (report, rows) = Example();
        rows.Rows[1]["sales.region"] = "East";
        Assert.Null(Read(report, rows, "sales.amount"));
        rows.Rows[1]["sales.region"] = "West";
        rows.Rows[1]["sales.amount"] = -1.5m;
        Assert.Null(Read(report, rows, "sales.amount"));
        rows.Rows[1]["sales.amount"] = decimal.MaxValue;
        Assert.Null(Read(report, rows, "sales.amount"));
    }

    [Fact]
    public void DeclinesOtherRankingAndMonthOrders()
    {
        var (report, rows) = Example();
        report.Groups[0].TopN!.Bottom = true;
        Assert.Equal(["West", "East"], Read(report, rows, "sales.amount")!.Select(c => c.Label));
        report.Groups[0].TopN!.Bottom = false;
        report.Groups[2].TopN = new() { Count = 1 };
        Assert.Null(Read(report, rows, "sales.amount"));
        report.Groups.RemoveAt(2);
        report.Groups[1] = new() { Level = 1, TableName = "sales", FieldName = "posted",
            Condition = GroupCondition.Monthly, SortOrder = GroupSortOrder.Descending };
        Assert.Null(Read(report, rows, "sales.amount"));
    }

    [Fact]
    public void BoundsTheNumberOfPoints()
    {
        var (report, rows) = Example();
        for (int i = 0; i < 257; i++)
            rows.Rows.Add(1, "East", new DateTime(2000, 1, 1).AddMonths(i), 1m, "b", 0, 2);
        Assert.Null(Read(report, rows, "sales.amount"));
    }
}
