using System.Data;
using RptStudio.Printing;

string templatePath = args.Length > 0
    ? args[0]
    : Path.Combine("tests", "fixtures", "meridian", "ProductCatalog.rpt");
if (!File.Exists(templatePath))
    templatePath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../..", "tests", "fixtures", "meridian", "ProductCatalog.rpt"));

byte[] template = File.ReadAllBytes(templatePath);

using var data = new DataSet("Catalog");

var product = data.Tables.Add("product");
product.Columns.Add("product_id", typeof(int));
product.Columns.Add("name", typeof(string));
product.Columns.Add("sku", typeof(string));
product.Columns.Add("supplier_id", typeof(int));
product.Columns.Add("category_id", typeof(int));
product.Columns.Add("uom_id", typeof(int));
product.Columns.Add("is_active", typeof(string));
product.Columns.Add("is_hazardous", typeof(string));
product.Columns.Add("currency_code", typeof(string));
product.Columns.Add("unit_price", typeof(decimal));
product.Columns.Add("description", typeof(string));
product.Columns.Add("image", typeof(string));
product.Columns.Add("weight_kg", typeof(decimal));
product.Rows.Add(1, "Fir Desk", "DESK-A", 20, 40, 7, "1", "0", "USD", 180.50m, "Solid fir", DBNull.Value, 22.50m);
product.Rows.Add(2, "Linen Chair", "CHAIR-B", 10, 40, 7, "1", "0", "USD", 95.25m, "Natural linen", DBNull.Value, 4.75m);
product.Rows.Add(3, "Unmatched Stool", "STOOL-X", 99, 40, 7, "1", "0", "USD", 40.00m);

var supplier = data.Tables.Add("supplier");
supplier.Columns.Add("supplier_id", typeof(int));
supplier.Columns.Add("name", typeof(string));
supplier.Rows.Add(10, "Cedar Supply");
supplier.Rows.Add(20, "Birch Works");

var catClass = data.Tables.Add("cat_class");
catClass.Columns.Add("category_id", typeof(int));
catClass.Columns.Add("parent_id", typeof(int));
catClass.Columns.Add("name", typeof(string));
catClass.Rows.Add(40, 30, "Furniture");

var catGroup = data.Tables.Add("cat_group");
catGroup.Columns.Add("category_id", typeof(int));
catGroup.Columns.Add("parent_id", typeof(int));
catGroup.Columns.Add("name", typeof(string));
catGroup.Rows.Add(30, 25, "Interior");

var catDivision = data.Tables.Add("cat_division");
catDivision.Columns.Add("category_id", typeof(int));
catDivision.Columns.Add("name", typeof(string));
catDivision.Rows.Add(25, "Home");

var uom = data.Tables.Add("uom");
uom.Columns.Add("uom_id", typeof(int));
uom.Columns.Add("code", typeof(string));
uom.Columns.Add("name", typeof(string));
uom.Rows.Add(7, "EA", "Each");

// Joined strictly by the report's saved table links, without using DataSet.Relations.
PrintedReport printed = await DataSetReport.RenderAsync(template, data);
PrintedPage firstPage = PrintedReport.ReadPage(printed.Pdf, 1);

Console.WriteLine($"Pages: {firstPage.Count}, PDF bytes: {printed.Pdf.Length}, Warnings: {printed.Warnings.Count}");
foreach (string warning in printed.Warnings) Console.Error.WriteLine(warning);
Console.WriteLine(firstPage.Text);
