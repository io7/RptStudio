using System.Data;
using RptStudio.Core;
using RptStudio.Printing;

byte[] template = ReportDocument.CreateFromTable("Entry", [
    new("Code", TableColumnType.Text),
    new("Label", TableColumnType.Text),
    new("Amount", TableColumnType.Decimal)
]);
var doc = ReportDocument.Open(template);
int details = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
doc = ReportDocument.Open(doc.InsertControl(new("", details, "Field", "CodeField", new(0, 0, 1800, 240)) { Binding = "Entry.Code" }));
doc = ReportDocument.Open(doc.InsertControl(new("", details, "Field", "LabelField", new(2000, 0, 3200, 240)) { Binding = "Entry.Label" }));
doc = ReportDocument.Open(doc.InsertControl(new("", details, "Field", "AmountField", new(5400, 0, 1800, 240)) { Binding = "Entry.Amount" }));
template = doc.SaveDesign(new());

using var rows = new DataTable();
rows.Columns.Add("Entry.Code", typeof(string));
rows.Columns.Add("Entry.Label", typeof(string));
rows.Columns.Add("Entry.Amount", typeof(decimal));
rows.Rows.Add("0001", "Nord", 313.90m);
rows.Rows.Add("0002", "Sør", -715.97m);

PrintedReport printed = await DataTableReport.RenderAsync(template, rows);
PrintedPage firstPage = PrintedReport.ReadPage(printed.Pdf, 1);

Console.WriteLine($"Pages: {firstPage.Count}, PDF bytes: {printed.Pdf.Length}, Warnings: {printed.Warnings.Count}");
Console.WriteLine(firstPage.Text);
