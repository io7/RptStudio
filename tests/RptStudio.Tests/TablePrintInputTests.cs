using System.Data;
using System.Text;
using System.Text.Json;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class TablePrintInputTests
{
    [Theory]
    [InlineData(false, "rows")]
    [InlineData(true, "data")]
    public void JsonLimitCountsEscapesAndTheFullEnvelope(bool named, string parameter)
    {
        const int limit = 8 * 1024 * 1024;
        using var set = new DataSet();
        var table = set.Tables.Add("Lines");
        table.Columns.Add("Caption", typeof(string));
        var row = table.Rows.Add("Å & \"sample\"");
        JsonDocument Encode() => named ? TablePrintInput.FromDataSet(set) : TablePrintInput.FromTable(table);
        using var initial = Encode();
        int used = Encoding.UTF8.GetByteCount(initial.RootElement.GetRawText());
        string exact = (string)row[0] + new string('x', limit - used);
        row[0] = exact;
        using (var accepted = Encode())
            Assert.Equal(limit, Encoding.UTF8.GetByteCount(accepted.RootElement.GetRawText()));

        row[0] = exact + "!";
        var error = Assert.Throws<ArgumentException>(Encode);
        Assert.Equal(parameter, error.ParamName);
        Assert.Contains("8 MiB", error.Message);
        Assert.Equal(exact + "!", row[0]);
    }

    [Fact]
    public void EveryTableSchemaIsCheckedBeforeAnyCellValue()
    {
        using var set = new DataSet();
        var entries = set.Tables.Add("Entries");
        entries.Columns.Add("Amount", typeof(double));
        entries.Rows.Add(double.PositiveInfinity);
        var other = set.Tables.Add("Other");
        other.Columns.Add("Duration", typeof(TimeSpan));

        var schemaError = Assert.Throws<ArgumentException>(() => TablePrintInput.FromDataSet(set));
        Assert.Equal("data", schemaError.ParamName);
        Assert.Contains("Duration", schemaError.Message);
        Assert.Contains("Other", schemaError.Message);
        var cellError = Assert.Throws<ArgumentException>(() => TablePrintInput.FromTable(entries));
        Assert.Equal("rows", cellError.ParamName);
        Assert.Contains("non-finite", cellError.Message);
        Assert.Equal(double.PositiveInfinity, entries.Rows[0][0]);
    }
}
