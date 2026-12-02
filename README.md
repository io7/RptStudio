# RptStudio

RptStudio opens Crystal Reports `.rpt` templates in Visual Studio or a local browser. Inspect the report layout, change a static label, and save a native `.rpt` file. Its report engine runs on .NET 10 without the SAP runtime.

## Edit in Visual Studio on Windows

The extension targets x64 Visual Studio 2022 version 17.14 and Visual Studio 2026. Install the x64 .NET 10 runtime if you do not already have the x64 .NET 10 SDK.

1. Download the **RptStudio-VisualStudio-x64** artifact from a successful **Visual Studio editor** workflow run. Extract `RptStudio.vsix`.
2. Close Visual Studio, open the VSIX, and select the Visual Studio installation you use.
3. In Visual Studio, open `samples/ReportCustomer.rpt`. If you have another Crystal designer installed, use **Open With… → RptStudio Report Editor**.
4. Select **Customers List** in the report outline or on the page. Change **Label text**.
5. Press **Ctrl+S** to save, or use **File → Save As** to write a separate report.

The outline, page and text field are native WPF controls in the document tab. A bundled process runs the .NET 10 report engine. If another program changes the source file while the tab is open, use **Save As** to keep your edits.

To build the installer on Windows, run `./tools/Build-Vsix.ps1` with the .NET 10 SDK and Visual Studio MSBuild installed. The script writes `artifacts/RptStudio.vsix`.

## Run the browser editor

From the repository root, run this command with the .NET 10 SDK.

```sh
dotnet run --project src/RptStudio.Web
```

Open http://127.0.0.1:5188 in your browser. The editor opens the included customer-list template. Report files are processed in memory by the local .NET application.

1. Select **Customers List** on the page.
2. Change **Label text** to **Customer directory**.
3. Select **Save copy**. The browser downloads `ReportCustomer-edited.rpt` and the editor opens the copy.

Use **Open report…** to try your own file. **Layout preview** hides the design guides. Database fields appear as placeholders.

## Format support

This first version supports the fixed-key, compressed `Contents` format used by the included Crystal Reports for Visual Studio sample. The layout view shows the main report's sections, text and field positions. It represents charts, images and subreports as objects. Saved rows, formula evaluation and print pagination are outside this version's scope.

The editor can change a uniquely named text object that contains one paragraph and one static text run. It accepts a single line of up to 2,048 characters from the Unicode Basic Multilingual Plane. Fields, mixed text, repeated object names and other unsupported objects are read-only. The file limit is 16 MiB and the expanded layout limit is 32 MiB.

Each save starts from the original compound file. The writer replaces the selected text records in the root `Contents` stream. Saving with no edits produces a byte-identical copy.

## Use the .NET library

Reference `src/RptStudio.Core/RptStudio.Core.csproj` from a .NET 10 project. Edit keys are report object names. The sample's heading is `Text1`.

```csharp
using RptStudio.Core;

var report = ReportDocument.Open(File.ReadAllBytes("samples/ReportCustomer.rpt"));
var labels = report.Layout.Sections.SelectMany(section => section.Objects)
    .Where(item => item.Editable);
foreach (var label in labels)
    Console.WriteLine($"{label.Name} = {label.Text}");

var copy = report.SaveCopy(new Dictionary<string, string> { ["Text1"] = "Customer directory" });
File.WriteAllBytes("Customer-directory.rpt", copy);
```

## Verify a change

```sh
dotnet build RptStudio.slnx -c Release
dotnet test RptStudio.slnx -c Release --no-build
```

The tests reopen saved files, compare the other compound-file streams, and check the bytes of untouched report records. They cover longer and shorter labels, accented text, empty labels and repeat saves.

For an independent format check, we opened the edited sample with `rpt-rs` 0.4.0 and compared its full report model before and after. Only the edited strings differed. Its PDF renderer printed both updated labels. Compatibility with the SAP desktop designer still needs a vendor round-trip test.

## License

RptStudio is available under the [MIT license](LICENSE). The reader, compound-file library and sample report have their own [license notices](THIRD-PARTY-NOTICES.md).
