using System.Data;
using RptStudio.Printing;

string templatePath = args.Length > 0
    ? args[0]
    : Path.Combine("tests", "fixtures", "meridian", "GroupDrawingsSubreport.rpt");
if (!File.Exists(templatePath))
    templatePath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../..", "tests", "fixtures", "meridian", "GroupDrawingsSubreport.rpt"));

byte[] template = File.ReadAllBytes(templatePath);

// One DataSet supplies tables to both the main report and its data-bound subreport
// by matching each scope's saved table aliases.
using var data = new DataSet("CustomerSummary");
var customers = data.Tables.Add("customer");
customers.Columns.Add("account_code", typeof(string));
customers.Columns.Add("name", typeof(string));
customers.Columns.Add("country", typeof(string));
customers.Columns.Add("tier", typeof(string));
customers.Columns.Add("credit_limit", typeof(decimal));
customers.Rows.Add("A01", "Alpha Supply", "Norway", "Key", 100.00m);
customers.Rows.Add("B02", "Birch Trading", "Norway", "Standard", 50.00m);
customers.Rows.Add("C03", "Cedar Works", "Sweden", "Key", -25.00m);

PrintedReport printed = await DataSetReport.RenderAsync(template, data);
PrintedPage firstPage = PrintedReport.ReadPage(printed.Pdf, 1);

Console.WriteLine($"Pages: {firstPage.Count}, PDF bytes: {printed.Pdf.Length}, Warnings: {printed.Warnings.Count}");
Console.WriteLine(firstPage.Text);
