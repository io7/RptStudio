# Third-party notices

## Desktop editor inventory

The [Visual Studio](https://github.com/io7/RptStudio/actions/runs/51595371725) and [VS Code](https://github.com/io7/RptStudio/actions/runs/51595371659) packages for 0.3.278 share a report engine. The tables list its dependencies. [A check](tools/check-package.cjs) compares the NuGet table with both packages in each build. The .NET runtime, ODBC driver and development tools are separate.

### Engine packages

The Windows worker contains a dependency manifest inside its executable. VS Code ships `engine/RptStudio.EditorHost.deps.json`. The extra packages in VS Code provide native libraries for Linux and macOS. The parser builds from the pinned source described below.

| Editor | Version | NuGet packages |
| --- | --- | --- |
| Both | 8.3.1.5 | `HarfBuzzSharp`, `HarfBuzzSharp.NativeAssets.Win32` |
| VS Code | 8.3.1.5 | `HarfBuzzSharp.NativeAssets.Linux`, `HarfBuzzSharp.NativeAssets.macOS` |
| Both | 1.5.3 | `Irony` |
| Both | 0.5.0 | `Majorsilence.Crystal.Converter`, `Majorsilence.Crystal.Model`, `Majorsilence.Crystal.RptEngine`, `Majorsilence.Crystal.Runtime` |
| Both | 26.11.18 | `Majorsilence.Forms`, `Majorsilence.Forms.Drawing.Common` |
| Both | 27.0.0-alpha.13 | `Majorsilence.Pdf`, `Majorsilence.Pdf.Security`, `Majorsilence.Reporting.DataProviders`, `Majorsilence.Reporting.RdlEngine`, `Majorsilence.Spreadsheet` |
| Both | 10.0.15 | `Microsoft.Data.Sqlite`, `Microsoft.Data.Sqlite.Core` |
| Both | 9.0.0 | `Microsoft.Win32.SystemEvents`, `System.Drawing.Common`, `System.Formats.Nrbf` |
| Both | 3.1.4 | `OpenMcdf` |
| Both | 0.1.16 | `PdfPig` |
| Both | 0.1.16.1 | `PdfPig.Filters.Dct.JpegLibrary` |
| Both | 0.1.16.2 | `PdfPig.Filters.Jbig2.PdfboxJbig2`, `PdfPig.Filters.Jpx.OpenJpeg` |
| Both | 0.1.16.8 | `PdfPig.Rendering.Skia` |
| Both | 2.1.13 | `SQLitePCLRaw.bundle_e_sqlite3`, `SQLitePCLRaw.core`, `SQLitePCLRaw.lib.e_sqlite3`, `SQLitePCLRaw.provider.e_sqlite3` |
| Both | 1.4.2 | `SharpZipLib` |
| Both | 3.119.4 | `SkiaSharp`, `SkiaSharp.HarfBuzz`, `SkiaSharp.NativeAssets.Win32` |
| VS Code | 3.119.4 | `SkiaSharp.NativeAssets.Linux`, `SkiaSharp.NativeAssets.macOS` |
| Both | 9.0.5 | `System.CodeDom` |
| Both | 8.0.0 | `System.Configuration.ConfigurationManager`, `System.Data.OleDb`, `System.Diagnostics.EventLog`, `System.Diagnostics.PerformanceCounter`, `System.Resources.Extensions`, `System.Security.Cryptography.ProtectedData` |
| Both | 10.0.16 | `System.Data.Odbc` |
| Both | 8.0.2 | `System.Security.Cryptography.Pkcs` |
| Both | 8.0.5 | `System.Security.Cryptography.Xml` |
| Both | 0.4.167 | `Topten.RichTextKit` |
| Both | 50.0.1 | `Wasmtime` |

### WebAssembly dependencies

Both editors embed the same formula interpreter and saved-row reader. The table includes dependencies from the normal Cargo trees for `wasm32-unknown-unknown` and `wasm32-wasip1`, including procedural macros used during compilation. The formula interpreter uses a modified copy of `rpt-formula`. The saved-row reader uses upstream code.

| Module | Version | Crates |
| --- | --- | --- |
| Saved rows | 2.0.1 | `adler2` |
| Saved rows | 0.14.0 | `cfb` |
| Saved rows | 1.0.7 | `fnv` |
| Both | 1.0.19 | `itoa` |
| Both | 2.8.3 | `memchr` |
| Saved rows | 0.9.1 | `miniz_oxide` |
| Both | 1.0.107 | `proc-macro2` |
| Both | 1.0.47 | `quote` |
| Saved rows | 0.4.0 | `rpt-data`, `rpt-model`, `rpt-reader` |
| Both | 0.4.0 | `rpt-format-value`, `rpt-formula` |
| Formulas | 1.0.229 | `serde`, `serde_derive` |
| Both | 1.0.229 | `serde_core` |
| Both | 1.0.154 | `serde_json` |
| Both | 3.0.10 | `syn` |
| Saved rows | 2.0.21 | `thiserror`, `thiserror-impl` |
| Both | 1.0.27 | `unicode-ident` |
| Saved rows | 1.29.3 | `uuid` |
| Saved rows | 1.1.0 | `web-time` |
| Both | 1.0.23 | `zmij` |

### Credits and license texts

Print preview uses [Majorsilence.Crystal.RptEngine 0.5.0](https://github.com/majorsilence/majorsilence.crystal/tree/v0.5.0), Majorsilence Reporting and [PdfPig.Rendering.Skia](https://github.com/BobLd/PdfPig.Rendering.Skia) for pagination, export and page display. Both editor packages include the [printing dependency licenses and notices](src/RptStudio.Printing/PRINTING-LICENSES.txt) as `Engine/PRINTING-LICENSES.txt`. These include the font notices from Majorsilence.Forms.Drawing.Common.

Static picture import uses SkiaSharp 3.119.4, also included with PDF rendering. Its license is in the printing notices. RptStudio supplies the four-color test image `tests/fixtures/PictureMark.png`.

The optional local database refresh uses Microsoft.Data.Sqlite 10.0.15 (MIT), SQLitePCLRaw 2.1.13 (Apache-2.0) and SQLite (public domain). The printing notices cover these components. RptStudio supplies the three fictional customer rows in `tests/fixtures/meridian/PreviewCustomers.sqlite`. The fictional products in `tests/fixtures/meridian/ProductPictures.sqlite` come from `LinkedProducts.json` and include two original solid-color PNGs.

SQL Server connections use System.Data.Odbc 10.0.16 (MIT). See the printing licenses and `Engine/ODBC-NOTICES.txt`. Install the Microsoft ODBC driver separately. RptStudio does not redistribute it.

The table join, in-memory print adapter and selection probe in `src/RptStudio.Printing` use code from the [upstream runtime and report engine at v0.5.0](https://github.com/majorsilence/majorsilence.crystal/tree/v0.5.0/src) under its MIT option. Copyright (c) 2026 Peter Gill.

The report reader builds [Majorsilence.Crystal.Parser at 17e8f0b](https://github.com/majorsilence/majorsilence.crystal/commit/17e8f0bb98f06654532804305aec53a907063e76) from source with [Model 0.5.0](https://github.com/majorsilence/majorsilence.crystal/tree/v0.5.0). This revision reads the native sign position for negative currency amounts. RptStudio uses the MIT option of the upstream license. The Contents and QESession stream codecs follow the format documented in the upstream implementation. Copyright (c) 2026 Peter Gill.

The example and test fixture is an unmodified copy of [ReportCustomer.rpt](https://github.com/devistic-dotnet-projects/Crystal-Report-Sample/blob/df77c741e1672ca9d0b031c386ffc36a498d8c6f/CReport/CrystalReport/ReportCustomer.rpt), distributed under the [upstream MIT license](https://github.com/devistic-dotnet-projects/Crystal-Report-Sample/blob/df77c741e1672ca9d0b031c386ffc36a498d8c6f/LICENSE). Copyright (c) 2023 My .Net Projects. SHA-256 `e7ac34d0901e98a8cc68bc790b9d96538f3b4a7a07d9892227748482b52e17bc`.

`src/RptStudio.Core/BlankText.tslv` contains the static Text3 object records from that MIT fixture. The text, name and placement were reset. The native insertion writer uses its default object, border and font settings. The field formatting records in `src/RptStudio.Core/FieldFormat.tslv` come from the CustomerCity1 object in the same fixture. They supply the default font, border and field display formats when placing a database field.

The range selection sample in `tests/fixtures/RangeCustomers.rpt` extends the same MIT customer template with fictional parameter records. Its generator is in `tests/RptStudio.Tests/ParameterRangeTests.cs`.

`src/RptStudio.Core/BlankReport.rpt` uses the five empty section layouts and default formatting from the MIT customer template. RptStudio rebuilt the compound file with an empty query session, UTC time zone and no database declarations, objects, reimport source or save history.

The linked-subreport samples `tests/fixtures/LinkedSubreport.rpt` and `tests/fixtures/SubreportNames.rpt` extend the same MIT template. Their generator in `tests/RptStudio.Tests/LinkedSubreportTests.cs` creates two placements of one embedded report. `SubreportNames.rpt` gives the placements different widths and names that produce the same sanitized filename. The preview JSON contains fictional rows.

`tests/fixtures/LinkSources.rpt` extends the same MIT sample with a parent formula and a single-value parameter. Its generator is in `tests/RptStudio.Tests/SubreportLinkSourceTests.cs`.

`tests/fixtures/OneSymbolPerPageGroups.rpt` is RptStudio's own invented report. It starts from `src/RptStudio.Core/BlankReport.rpt` with an invented three-column Ledger table. SAP Crystal Reports for Visual Studio SP40 added the table, two Details fields, a group on the code and an amount field in the group header with a floating "$" and One symbol per page on, and saved it through its report application server. The test supplies fictional rows. SHA-256 `6b628c9777b0c9136d10eea1f89876d0f925d89360f459342ba39d2e1bcb9e83`.

The subreport continuation samples `tests/fixtures/SubreportContinuation.rpt`, `tests/fixtures/SubreportContinuationBare.rpt` and `tests/fixtures/SubreportContinuationGroupFooter.rpt` are RptStudio's own invented reports. They start from `src/RptStudio.Core/BlankReport.rpt` with an invented two-column Item table. SAP Crystal Reports for Visual Studio SP40 added the table, the name field, the group, the page fields, margins and section settings and saved them through its report application server. RptStudio's insertion API placed the two captions and embedded the Lines report. The tests supply fictional rows. SHA-256 `43b68afe56621cca4c48b4154a464f439641b28b05599b3a4dde37b6f3e53eab`, `ea0c2398d72f7ea3a6e0d8c106c4d0d7b7c15a03aa36024f10f15798d92a4103` and `12800306c777d061820b551787ff25ac1e2c18a976df4308ec2e1e49222447c0`.

The following terms apply to all the MIT-licensed works listed above.

> Permission is hereby granted, free of charge, to any person obtaining a copy
> of this software and associated documentation files (the "Software"), to deal
> in the Software without restriction, including without limitation the rights
> to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
> copies of the Software, and to permit persons to whom the Software is
> furnished to do so, subject to the following conditions:
>
> The above copyright notice and this permission notice shall be included in all
> copies or substantial portions of the Software.
>
> THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
> IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
> FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
> AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
> LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
> OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
> SOFTWARE.

The compound-file reader and writer use the unmodified [OpenMcdf 3.1.4](https://github.com/openmcdf/openmcdf/tree/11ffb7cafff6eea99639df6b2b249dcf6bcca3ef) NuGet library. Copyright © 2010–2026 Federico Blaseotto and Jeremy Powell. Its source is available at that revision under [MPL-2.0](https://www.mozilla.org/MPL/2.0/).

Row and print previews use the [RptStudio edition of `rpt-formula`](src/RptStudio.Formulas/vendor/rpt-formula) and the unmodified `rpt-format-value` crate from [rpt-rs 0.4.0, including their source](https://github.com/MrSrsen/rpt-rs/tree/3f5beb51dd34d36c4a4326280d25f473b44889d1/crates), under MPL-2.0. The MIT adapter and Cargo.lock are in `src/RptStudio.Formulas`. [Wasmtime for .NET 50.0.1](https://github.com/bytecodealliance/wasmtime-dotnet/tree/4aac1a5958f4da2dadca4ae84e16004516372dd6) runs the module under the Apache-2.0 license with LLVM exception. Both editor packages include the [formula dependency licenses and notices](src/RptStudio.Formulas/THIRD-PARTY-LICENSES.txt) in the engine directory.

The offline saved-row reader uses the unmodified `rpt-reader`, `rpt-model`, `rpt-data` and formula crates from the same MPL-2.0 revision. Its MIT adapter and locked dependencies are in `src/RptStudio.SavedRows`. Both editors include the source reference and associated licenses in the engine notices. The installed tests fetch the [upstream synthetic orders fixture](https://github.com/MrSrsen/rpt-rs/blob/3f5beb51dd34d36c4a4326280d25f473b44889d1/tests/fixtures/reports/synthetic/paging_records_per_page.rpt) and [synthetic grouped lines](https://github.com/MrSrsen/rpt-rs/blob/3f5beb51dd34d36c4a4326280d25f473b44889d1/tests/fixtures/reports/synthetic/underlay_span_group.rpt) into the local test cache and verify both SHA-256 digests. The saved-subreport test embeds the lines report in the orders footer.

[SharedInvoices.rpt](tests/fixtures/meridian/SharedInvoices.rpt) is the unmodified [Meridian shared-variable probe](https://github.com/MrSrsen/rpt-rs/blob/3f5beb51dd34d36c4a4326280d25f473b44889d1/tests/meridian/reports/probes/22_shared_variables.rpt), distributed under [MPL-2.0](tests/fixtures/meridian/LICENSE). SHA-256 is `095bc2b6e44473243bbe32a021e63f88b99ac04a25a78031e5c1ea6f0530c200`.

The desktop tests use an unmodified [Meridian fictional product catalog](https://github.com/MrSrsen/rpt-rs/blob/3f5beb51dd34d36c4a4326280d25f473b44889d1/tests/meridian/reports/sales/02_product_catalog.rpt), distributed under the [upstream MPL-2.0 license](tests/fixtures/meridian/LICENSE). SHA-256 `840329b8b059b79ae160a0b757f2637a33852c0014ae462119103d89e7f301fd`. [SuppressionDialects.rpt](tests/fixtures/meridian/SuppressionDialects.rpt) derives from that catalog under [MPL-2.0](tests/fixtures/meridian/LICENSE), storing the alternate-row band condition in the Basic dialect while keeping the hazardous-product condition in Crystal syntax; its generator is in `tests/RptStudio.Tests/SuppressionFormulaTests.cs`. SHA-256 `8a77bbcf4b6a7e137071eec9a49e89a77214a9e17e7a7b4f082f9f329d4d2c98`. The component gallery extends the MIT ReportCustomer fixture with generated control records and an original two-pixel bitmap.

The [Meridian Basic syntax fixture](https://github.com/MrSrsen/rpt-rs/blob/3f5beb51dd34d36c4a4326280d25f473b44889d1/tests/meridian/reports/probes/20_basic_syntax.rpt) is from the same MPL-2.0 source. SHA-256 `fd1d80064893fb606d20e855fd8c7481df30cd6bd0100cef9c737198caef83d2`. The derived [WideShape fixture](tests/fixtures/meridian/WideShape.rpt) has two page-header sections and a box with a 50,000-twip right coordinate. RptStudio modified the section and drawing records for its tests. The derivative uses the same [MPL-2.0 license](tests/fixtures/meridian/LICENSE).

[GroupDrawings.rpt](tests/fixtures/meridian/GroupDrawings.rpt) also derives from the Meridian Basic syntax fixture under [MPL-2.0](tests/fixtures/meridian/LICENSE). RptStudio added an ascending customer-tier group, a credit-limit subtotal, and two colored drawings that extend from the group header into the footer. SHA-256 `998e4e9a7bf0964bab35bad0ebf20590b281b070fa156db93c3e5c4a362d8fa5`. [EmbeddedGroupDrawings.rpt](tests/fixtures/meridian/EmbeddedGroupDrawings.rpt) combines the same MPL-2.0 parent and child fixtures with two unequal-width linked placements in the parent's Details section. Its generator is in `tests/RptStudio.Tests/EmbeddedGroupDrawingTests.cs`. SHA-256 `3ede8b2d2c1bb5f78d2ddca10def573db44849552638cc3e1b647f11061a9244`.

[GroupDrawingsSpan.rpt](tests/fixtures/meridian/GroupDrawingsSpan.rpt), [GroupDrawingsNested.rpt](tests/fixtures/meridian/GroupDrawingsNested.rpt) and [GroupDrawingsRepeat.rpt](tests/fixtures/meridian/GroupDrawingsRepeat.rpt) derive from GroupDrawings.rpt under [MPL-2.0](tests/fixtures/meridian/LICENSE). SAP Crystal Reports for Visual Studio SP40 edited and saved them through its report application server. Each replaces the group guide with a line that SAP drew from the group header into the footer and adds four colored boxes with different Close Border on Page Break settings. GroupDrawingsNested.rpt adds an inner account-code group with its own line and box. GroupDrawingsRepeat.rpt repeats the group header on each page. SHA-256 `29a05092087f066cbec599d94976cb1f832e8952a5a8f8f2c96dab5634ad88cc`, `ec511b8512350f96a11707b2f33923d1f71283bc23c0e0a160b8902979ed3543` and `fa10a716e231f741733bcc14c0c1d3487d97f238e50a303f8400b6c4f0768973`.

The following fixtures in [tests/fixtures/meridian](tests/fixtures/meridian) derive from the same files under [MPL-2.0](tests/fixtures/meridian/LICENSE), and SAP Crystal Reports for Visual Studio SP40 edited and saved each of them in the same way:

- GroupDrawingsPageFooterSuppressed.rpt suppresses the page footer of GroupDrawingsSpan.rpt. SHA-256 `f0281ecdbb19ddf84cd0c8c3f66d8394be92ff4701aba778455f2d64c1f87251`.
- GroupDrawingsNestedRepeatOuter.rpt repeats the outer group header of GroupDrawingsNested.rpt. SHA-256 `f856f80e6e28fe600b97931fec2bb953c39d017fdad47972cf849ae864dd61ba`.
- GroupDrawingsTwoPageHeaders.rpt adds an empty second page header section to GroupDrawingsSpan.rpt. SHA-256 `12c6566c1631d4e7deedd62e51b42a231e7648056ebff549b4a0428befe28d3a`.
- GroupDrawingsPageHeaderSuppressed.rpt suppresses the page header of GroupDrawingsSpan.rpt. SHA-256 `fd0e158ffc69a7f3f46d905309acb1a492e24dbb8c2d2b07729dbdbd67c4cdab`.
- GroupDrawingsPageHeaderAfterFirst.rpt suppresses the page header of GroupDrawingsSpan.rpt after the first page, by formula. SHA-256 `90b778af075fbf18ee54b27086fdc0973dec9b7c5ea821948f4434281fbc85c2`.
- GroupDrawingsShadow.rpt gives two boxes of GroupDrawingsSpan.rpt a drop shadow. SHA-256 `03b3e40f200f97262ef3c19edbc0cbaf5aee0d2443a782ef79f905f5920ef7c5`.
- GroupDrawingsExtend.rpt replaces the group guide of GroupDrawings.rpt with a line and adds a box, both set to Extend to Bottom of Section. SHA-256 `e9de09c7a1f66ac09b348c785b360a9a60803f49d296c4c0eb59293b49dfc470`.
- GroupDrawingsGrowing.rpt lets the detail name field of GroupDrawingsSpan.rpt's layout grow. SHA-256 `af4ff30e12fa14cd94f9e30fffc8ef9fbdc03790c6d3eaf97db957cbfb6a860c`.
- GroupDrawingsSuppressedDetail.rpt suppresses the details of GroupDrawingsSpan.rpt's layout by formula. SHA-256 `16a19fe0e0e50b5a8dd7682397bf0cd34fd6b8df413d06849c5def23a555a33a`.
- GroupDrawingsSubreport.rpt places GroupDrawingsSpan.rpt's layout as a subreport in the details of BasicSyntax.rpt. SHA-256 `35230f03eabb3c83707debb3ca7f338cd5a0abcc5a882b712c781febb8c29096`.
- GroupDrawingsSuppressedFooter.rpt suppresses the group footer of GroupDrawingsSpan.rpt's layout. SHA-256 `0e4ca34dea113de125b86ac336f23559f03dbbca801b350247622d3e95eb69db`.

The unmodified [Meridian invoice-aging cross-tab](https://github.com/MrSrsen/rpt-rs/blob/3f5beb51dd34d36c4a4326280d25f473b44889d1/tests/meridian/reports/sales/05_invoice_aging_crosstab.rpt) is from the same MPL-2.0 source. SHA-256 `f8568d0f321d61cfdc1d8eb2b2f4e24af840bcac13e08cdecf80de7596db6e76`. RptStudio supplies its own two fictional preview rows.

The ten test reports below use material from three Meridian examples in rpt-rs. Their [MPL-2.0 license](tests/fixtures/meridian/LICENSE) also appears in [tests/fixtures/LICENSE-MERIDIAN](tests/fixtures/LICENSE-MERIDIAN) for the six reports outside the `meridian` folder.

| Test report | Meridian source | SHA-256 of test report |
|---|---|---|
| [EmbeddedPrintCounter.rpt](tests/fixtures/EmbeddedPrintCounter.rpt) | [SharedInvoices.rpt](tests/fixtures/meridian/SharedInvoices.rpt) | `6fa488ab5446e10ee6d5e72e35eb9f5e68957a0785e478ce766a27e1387e8061` |
| [EmbeddedSingleCounter.rpt](tests/fixtures/EmbeddedSingleCounter.rpt) | [SharedInvoices.rpt](tests/fixtures/meridian/SharedInvoices.rpt) | `6f010bcc0c0d77b76783736fc5bca3613142cf2889084f8d7f1a55ea415f9f07` |
| [HeaderDetailSections.rpt](tests/fixtures/HeaderDetailSections.rpt) | [BasicSyntax.rpt](tests/fixtures/meridian/BasicSyntax.rpt) | `fb05b0236f33e313f47e5a17e267f0217dd3edec5c5b832c340355ae9195bd77` |
| [LinkedCountedChild.rpt](tests/fixtures/LinkedCountedChild.rpt) | [BasicSyntax.rpt](tests/fixtures/meridian/BasicSyntax.rpt) and the query session from [SharedInvoices.rpt](tests/fixtures/meridian/SharedInvoices.rpt) | `c77fae6847985b9e8b288d9f304914169c8d991f8aa87987f710765ff5ab0216` |
| [MixedTextFields.rpt](tests/fixtures/MixedTextFields.rpt) | [SharedInvoices.rpt](tests/fixtures/meridian/SharedInvoices.rpt) | `94248cb9c615b08e8aeda975b554f97dbd8f284583a842904770e381ffd9833c` |
| [MixedTextParagraphs.rpt](tests/fixtures/MixedTextParagraphs.rpt) | [SharedInvoices.rpt](tests/fixtures/meridian/SharedInvoices.rpt) | `18ad8f711ec4a64d856f51e87496ea38fce26abfe66fe617fd5fcc92a0a5a7f4` |
| [InvoiceAgingGroupFooter.rpt](tests/fixtures/meridian/InvoiceAgingGroupFooter.rpt) | [InvoiceAging.rpt](tests/fixtures/meridian/InvoiceAging.rpt) | `7a93dfd103fe4df4b37ea6622fe9800116cbee53c51d4af85eeddbb802c87292` |
| [InvoiceAgingRecordSort.rpt](tests/fixtures/meridian/InvoiceAgingRecordSort.rpt) | [InvoiceAging.rpt](tests/fixtures/meridian/InvoiceAging.rpt) | `9c9ccd2b0bd85e67082469d31b6ff79d9eed351b45d2e693b3d48995d683351e` |
| [InvoiceAgingReportFooter.rpt](tests/fixtures/meridian/InvoiceAgingReportFooter.rpt) | [InvoiceAging.rpt](tests/fixtures/meridian/InvoiceAging.rpt) | `2355ef27888987f5f3c46a7763b0ba4c1286082905c52b0facb5ce637127d837` |
| [RecordFormulaConsumers.rpt](tests/fixtures/meridian/RecordFormulaConsumers.rpt) | [BasicSyntax.rpt](tests/fixtures/meridian/BasicSyntax.rpt) | `b2c9b2103c5cb8ed04e1ca8fb796fdc51a0bc4715a930e11e55e171be5397944` |

The unmodified [Meridian transit-time report](https://github.com/MrSrsen/rpt-rs/blob/3f5beb51dd34d36c4a4326280d25f473b44889d1/tests/meridian/reports/freight/10_transit_time_analysis.rpt) is from the same MPL-2.0 source. SHA-256 `5b2cde51cf26a59458ebecc02b3879758ac032358869990c1fe84ca0a5b32bb9`. RptStudio supplies the three fictional shipment rows.

The unmodified [Meridian carrier scorecard](https://github.com/MrSrsen/rpt-rs/blob/3f5beb51dd34d36c4a4326280d25f473b44889d1/tests/meridian/reports/freight/09_carrier_scorecard.rpt) (`tests/fixtures/meridian/CarrierScorecard.rpt`) is from the same MPL-2.0 source. SHA-256 `d40cb1aecbedc5e6454b65a3db4dc336b23da0b4fa39f5b854680f8886aa6062`. [ConditionalFormatDialects.rpt](tests/fixtures/meridian/ConditionalFormatDialects.rpt) derives from that scorecard under [MPL-2.0](tests/fixtures/meridian/LICENSE), storing the group-header background color condition in Basic syntax while keeping the carrier-name font color condition in Crystal syntax; its generator is in `tests/RptStudio.Tests/ConditionalFormatTests.cs`. SHA-256 `ebb8926005b5f0e1b9f69e1361323204643fed4cf6e1da9f29c088b3605ea13a`. RptStudio supplies the two fictional carrier rows in `CarrierScorecard.json`.

The unmodified [Meridian operational manifest](https://github.com/MrSrsen/rpt-rs/blob/3f5beb51dd34d36c4a4326280d25f473b44889d1/tests/meridian/reports/freight/07_operational_manifest.rpt) is stored in `tests/fixtures/meridian/OperationalManifest.rpt` under [MPL-2.0](tests/fixtures/meridian/LICENSE). Its SHA-256 is `358f1c3dcd6183cdf444b136d1748ff423057b314c7d277c2a95ae660142a926`. RptStudio supplies the fictional date-group rows for the manifest and the fictional scorecard rows in `DateScorecards.json`.

The print regression reports `ScriptChartSeries.rpt` and `ScriptChartCategory.rpt` are derived from the [synthetic sales chart](https://github.com/MrSrsen/rpt-rs/blob/3f5beb51dd34d36c4a4326280d25f473b44889d1/tests/fixtures/reports/synthetic/chart_baseline.rpt). `ScriptRunningTotal.rpt` is a reduced version of the Meridian customer statement with a calculated operand. RptStudio modified these three fixtures and saved them with Crystal Reports. They carry the same [MPL-2.0 license](tests/fixtures/meridian/LICENSE).

`TemporalDates.rpt`, `TemporalTimes.rpt` and `TemporalStamps.rpt` in `tests/fixtures/meridian/` derive from the Meridian Basic syntax fixture under [MPL-2.0](tests/fixtures/meridian/LICENSE). RptStudio reduced it to the customer table, added Date, Time and DateTime formulas in Crystal and Basic syntax and one line of fields for each format setting, and saved the reports with Crystal Reports. `TemporalTimes.rpt` and `TemporalStamps.rpt` were saved on an ADO.NET DataSet of fictional rows. `TemporalFormats.json` holds those rows and the text Crystal Reports printed for them, on an en-US machine and with the printing thread's locale set to nb-NO, de-DE and en-GB. SHA-256: `61517728167ed0224d07a290d3e7f2995b7a72b1e52e72d7e4d1385e5ca8be08`, `e3513f82934774c44b5d11ce7c8fbbfb9d1b04a161e90beff3e4e91753d8ccea` and `5e1205c5ed422e641d5785e4b1667df90f0707cd034f0ec2e6c69fa0bd1889dc`.

The unmodified [Meridian customer statement](https://github.com/MrSrsen/rpt-rs/blob/3f5beb51dd34d36c4a4326280d25f473b44889d1/tests/meridian/reports/sales/01_customer_statement.rpt) is stored in `tests/fixtures/meridian/CustomerStatement.rpt` under [MPL-2.0](tests/fixtures/meridian/LICENSE). Its SHA-256 is `ed5e1b0a04df774edb5156cab81f9d5b6a9a98fcdf0c904ca18389eb7dbf535e`. RptStudio supplies the two fictional invoice rows in `StatementFields.json`.

The unmodified [Meridian summary functions report](https://github.com/MrSrsen/rpt-rs/blob/3f5beb51dd34d36c4a4326280d25f473b44889d1/tests/meridian/reports/probes/23_summary_ops.rpt) is stored in `tests/fixtures/meridian/SummaryFunctions.rpt` under [MPL-2.0](tests/fixtures/meridian/LICENSE). Its SHA-256 is `825f16aedb1dda209e2856654e927d95e7f7d7d19c495956184488bd7d2a0dfe`. RptStudio supplies the five fictional rows in `SummaryCustomers.json`.

The 15 running-total print reports in `tests/fixtures/runningtotals` derive from the [Meridian Basic syntax fixture](tests/fixtures/meridian/BasicSyntax.rpt) under MPL-2.0. Crystal Reports removed its objects and formulas and kept its fictional `customer` table and query session. RptStudio then added the running totals, formulas and groups with Crystal Reports and its own writer. A copy of the [MPL-2.0 license](tests/fixtures/runningtotals/LICENSE) is in that folder. The SHA-256 values: `E1C-Number.rpt` `4c559b09e4724838104410d5efdc87be44fc08a3d8e1739144ba8e2ae0d9319c`, `E2-Number.rpt` `39c19cb2ab306de5b44fbccf147cd9e70117bd9f946d7b2fce2f328ee07d6491`, `RtEval-placed.rpt` `d535872e3209c5919336102aa896ca3464bd17d4bf2b9d310c0f08c4b00c91a6`, `RtGroupBands.rpt` `7f354ca37d2b09847fcd5595ff6c38964f5507794881625218b68dc230f20f90`, `RtOpsBoolean-placed.rpt` `63800e906f52a43a6d09be41273f018a816cc5178c66cf9298ab62312753200f`, `RtOpsCurrency-placed.rpt` `cfbec9733cc8fea432c7c9423ffe7d9c2a7be1599a87ae2ae3617f502b730196`, `RtOpsDate-placed.rpt` `826c3f34529cefca33577a85f5e0326584e637319668eb68fc7f9973dda85be4`, `RtOpsDateTime-placed2.rpt` `5cb3dd1144f8fa7f292d8c747ec9359b272a898ed8500c7d782e05d51a9dabf2`, `RtOpsInt-placed.rpt` `b3b6b8da985ced6b52f56133b40ace8fde1b6cac81bd6935c2865169bcd45ff7`, `RtOpsNumber-placed.rpt` `3887df55e3e62c9036ecb587e3dfa09768ce17578fb02261b721c082a7828729`, `RtOpsString-placed.rpt` `2749f0a0b60f1bb6d0e811b9c463ddbf40680369f4fbb46665843eb964d43865`, `RtOpsTime-placed.rpt` `00478748f9119f6e456d8eb2501697459605825ee99765bc9ec62431f63a808f`, `RtPage-placed.rpt` `ebd3027227a4f4a5e42e8ad900fc2719e5f38a6df177061a527ad64b27c6596c`, `RtReset-placed.rpt` `99c18748b988870a8e86d5a292441715ff556e4c77425800210ca177e3f853b5` and `add.rpt` `f5ae94fd65b7077d0d2738e5965476aab4dc8b686a7344336fe79bac9bf60bcf`. RptStudio supplies the fictional rows in `Rows16.json`, `Rows60.json` and `V8-case.json` (invented names that differ only in case). Each `.sap.txt` file holds the text Crystal Reports printed for its report with those rows; `RtOpsString-placed__V8-case.sap.txt` is `RtOpsString-placed.rpt` with `V8-case.json`.

The 26 parameter-authoring reports in `tests/fixtures/parameters` derive from the [Meridian Basic syntax fixture](tests/fixtures/meridian/BasicSyntax.rpt) under MPL-2.0. SAP Crystal Reports for Visual Studio SP40 added the parameter fields and saved the reports through its report application server. The `usage_*` reports also hold two added formulas, two added sections and placed fields that use the parameters. A copy of the [MPL-2.0 license](tests/fixtures/parameters/LICENSE) is in that folder. The SHA-256 values: `none.rpt` `1ce471993775947c313618a7a50a3ecebd5ce14769b381ab2ffe549f44617217`, `s_base.rpt` `c97052800c4584d88d13c12eee161d958441a4acb703bd4fbc3cb4ec0ae370cc`, `s_mask.rpt` `e168001dd1b7a8ba918618b06b67f80d5e7726af52ce4f76eca0a5d2c90714ce`, `s_minmax.rpt` `b1a3ea1c133242987b8517ef4431192ae0d166f253f0fcf7e0740e0bf28af95e`, `s_multi_both.rpt` `b0180c8166a35cd987dd5b51adbfb1f706d14fa1e89865e15fd910efe9874604`, `s_multi_range.rpt` `4fb18fd7de202e7904fec45ac615e5616389ee2d57401a01e456bee9b8aaae7e`, `s_nocustom.rpt` `329e71a96d9dcda6ac791a3a2ae9c4084b7980c395445a185d7e11873d0a56e3`, `s_noprompt.rpt` `5513c9f8a2c3e49203088a322651139900ffaa17403d181a218722cfd78e59f0`, `s_nullable.rpt` `708fe3f5370765e1383b460cf3317d5ea7464efb394e0559ee291fce209b6122`, `s_opt.rpt` `d9ee38890ae17275de5772e8a03efc0b3df8d6a892a209e8364bd8ef34beadcc`, `s_shown.rpt` `24c18c8f5d13e382bb6ba331c41e9beb9c043e1a99158cdb916be6e16ccaaac4`, `s_shown_ro.rpt` `df6bfcda1ef05929b3ca200647f81cd7b653ba71d80c541a4155351a6f99e521`, `t_bool.rpt` `da634272e06e6f8ac36eddb2d14f3ef7098adc907da642a1b53c93ffaff98a96`, `t_currency.rpt` `5bb02534fb595055cb27007736dd240cbed444423c8fb4b5fd7886dfc829b5dc`, `t_date.rpt` `612800e356122d60825c28c1b323c5b737e12c52ee3b6ffd434ca287e35c386a`, `t_date_norange.rpt` `6106c26fb62846450bb039e9b57fba6f13eb0ae0e384509b3065911a4da35d15`, `t_datetime.rpt` `a9a6033f38c53432d046d6f9b1af8d46272ad2bb8671d6dafef5f36baf3a60f0`, `t_multi_initial.rpt` `3d2f7fe67f29ddff93617c456c58b00eba3524ed6faaa837d0ea92b5a0c23b0e`, `t_number.rpt` `bc034d884a96cfa47ba5a8ac20a34427efb13a781d3e8964394b1612ed8b7a04`, `t_number_nolimit.rpt` `2da3685e566b3627e7bb7d3469363926fc123b70ad71845da2f5ffb3d80d1020`, `t_number_range.rpt` `a57e81f07ec7c84005416c492adfabb6b5deca3f15dbf82e217b9e74ff089778`, `t_time.rpt` `14aca161533e2c5684e21ce97c7981f734a3b1cabcb4c335864cb65cac5df78c`, `t_two.rpt` `10a4c1e8128b96a9dd827386d9744d8132b9b3eca10c5815328defc1cfe1b871`, `usage_base.rpt` `668a5125299917f8f7c0223484b6d62b5e8f609f270156b4c072b343df71df67`, `usage_del_placed.rpt` `3d52c3ba68cabc46ca2eb5cc11d3972fecabbf45bd4d17b44367082863440de8` and `usage_del_unused.rpt` `9a9619db8b5781e390ea74c6b86ce1aa6fd14360d9c201425c2a8ce7636c9494`.

The invented ledger reports in `tests/fixtures/ledger` start from `src/RptStudio.Core/BlankReport.rpt` (above) and an invented `Entry` table; they use no Meridian file. For `Ledger.rpt`, Crystal Reports added the table, a group, a record sort, formulas and running totals; io7's test tools then wrote the N and P that Crystal Reports does not save, and RptStudio placed the totals with its own writer. For `LedgerFlat.rpt`, Crystal Reports added the table and one running total that no section shows. The SHA-256 values: `Ledger.rpt` `a4c11d126f6b963715c00d4b30386466395b6170ddfc90b08862c28c49ab724b` and `LedgerFlat.rpt` `e581899bc6870c2280a03b1116f82bc70e1da3d579138d9a9cd31574f30f586f`. RptStudio supplies the invented rows in `LedgerRows.json` and `LedgerRowsReversed.json`. Each `.sap.txt` file holds the text Crystal Reports printed for `Ledger.rpt`, or for a variant that RptStudio's writer made from it, with those rows.

The invented report `tests/fixtures/SpanningLines.rpt` starts from `src/RptStudio.Core/BlankReport.rpt` (above) and uses no Meridian file. RptStudio added one line to the report header and stored its end in the Details section; its generator is in `tests/RptStudio.Tests/SpanningDrawingRecordTests.cs`. SHA-256 `97f88e7762e06a81971ee145bfd25e535e579359c8b152c4fe97bd0fe07c6912`.

The editor sample [Legacy85Layout.rpt](tests/fixtures/Legacy85Layout.rpt) is an invented order list. [LegacyArchiveWriter](tests/RptStudio.Tests/Legacy85/LegacyArchiveWriter.cs) creates it from scratch with one customer group. It contains no records from the public test collection.

The same writer creates [Legacy85Upgrade.rpt](tests/fixtures/Legacy85Upgrade.rpt) with a group order formula and two search formulas. [UpgradeCopyTests](tests/RptStudio.Tests/Legacy85/UpgradeCopyTests.cs) regenerates the file and compares every byte.

## Crystal Reports 8.5 test collection

The layout tests use 23 reports from [RelatoriosCrystalReports02](https://github.com/jorgerodriguesdev/RelatoriosCrystalReports02/tree/ab135038ebd68b7e98f53fbb8e934ac4212881e7) or its [mirror](https://github.com/bravesoftdz/RelatoriosCrystalReports02/tree/ab135038ebd68b7e98f53fbb8e934ac4212881e7). The [manifest](tests/fixtures/legacy85/manifest.json) lists the source paths and SHA-256 hashes. The repository includes derived test facts. The test setup downloads the reports separately.

MIT License

Copyright (c) 2019 DódeDev

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
