# Third-party notices

Print preview uses [Majorsilence.Crystal.RptEngine 0.5.0](https://github.com/majorsilence/majorsilence.crystal/tree/v0.5.0), Majorsilence Reporting and [PdfPig.Rendering.Skia](https://github.com/BobLd/PdfPig.Rendering.Skia) for pagination, export and page display. Both editor packages include the [printing dependency licenses and notices](src/RptStudio.Printing/PRINTING-LICENSES.txt) as `Engine/PRINTING-LICENSES.txt`. These include the font notices from Majorsilence.Forms.Drawing.Common.

Static picture import uses SkiaSharp 3.119.4, also included with PDF rendering. Its license is in the printing notices. RptStudio supplies the four-color test image `tests/fixtures/PictureMark.png`.

The optional local database refresh uses Microsoft.Data.Sqlite 10.0.15 (MIT), SQLitePCLRaw 2.1.13 (Apache-2.0) and SQLite (public domain). The printing notices cover these components. RptStudio supplies the three fictional customer rows in `tests/fixtures/meridian/PreviewCustomers.sqlite`. The fictional products in `tests/fixtures/meridian/ProductPictures.sqlite` come from `LinkedProducts.json` and include two original solid-color PNGs.

The table join, in-memory print adapter and selection probe in `src/RptStudio.Printing` use code from the [upstream runtime and report engine at v0.5.0](https://github.com/majorsilence/majorsilence.crystal/tree/v0.5.0/src) under its MIT option. Copyright (c) 2026 Peter Gill.

The report reader builds [Majorsilence.Crystal.Parser at 17e8f0b](https://github.com/majorsilence/majorsilence.crystal/commit/17e8f0bb98f06654532804305aec53a907063e76) from source with [Model 0.5.0](https://github.com/majorsilence/majorsilence.crystal/tree/v0.5.0). This revision reads the native sign position for negative currency amounts. RptStudio uses the MIT option of the upstream license. The Contents and QESession stream codecs follow the format documented in the upstream implementation. Copyright (c) 2026 Peter Gill.

The example and test fixture is an unmodified copy of [ReportCustomer.rpt](https://github.com/devistic-dotnet-projects/Crystal-Report-Sample/blob/df77c741e1672ca9d0b031c386ffc36a498d8c6f/CReport/CrystalReport/ReportCustomer.rpt), distributed under the [upstream MIT license](https://github.com/devistic-dotnet-projects/Crystal-Report-Sample/blob/df77c741e1672ca9d0b031c386ffc36a498d8c6f/LICENSE). Copyright (c) 2023 My .Net Projects. SHA-256 `e7ac34d0901e98a8cc68bc790b9d96538f3b4a7a07d9892227748482b52e17bc`.

`src/RptStudio.Core/BlankText.tslv` contains the static Text3 object records from that MIT fixture. The text, name and placement were reset. The native insertion writer uses its default object, border and font settings. The field formatting records in `src/RptStudio.Core/FieldFormat.tslv` come from the CustomerCity1 object in the same fixture. They supply the default font, border and field display formats when placing a database field.

The range selection sample in `tests/fixtures/RangeCustomers.rpt` extends the same MIT customer template with fictional parameter records. Its generator is in `tests/RptStudio.Tests/ParameterRangeTests.cs`.

`src/RptStudio.Core/BlankReport.rpt` uses the five empty section layouts and default formatting from the MIT customer template. RptStudio rebuilt the compound file with an empty query session, UTC time zone and no database declarations, objects, reimport source or save history.

The linked-subreport samples `tests/fixtures/LinkedSubreport.rpt` and `tests/fixtures/SubreportNames.rpt` extend the same MIT template. Their generator in `tests/RptStudio.Tests/LinkedSubreportTests.cs` creates two placements of one embedded report. `SubreportNames.rpt` gives the placements different widths and names that produce the same sanitized filename. The preview JSON contains fictional rows.

`tests/fixtures/LinkSources.rpt` extends the same MIT sample with a parent formula and a single-value parameter. Its generator is in `tests/RptStudio.Tests/SubreportLinkSourceTests.cs`.

The following terms apply to both MIT-licensed works.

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

The unmodified [Meridian invoice-aging cross-tab](https://github.com/MrSrsen/rpt-rs/blob/3f5beb51dd34d36c4a4326280d25f473b44889d1/tests/meridian/reports/sales/05_invoice_aging_crosstab.rpt) is from the same MPL-2.0 source. SHA-256 `f8568d0f321d61cfdc1d8eb2b2f4e24af840bcac13e08cdecf80de7596db6e76`. RptStudio supplies its own two fictional preview rows.

The unmodified [Meridian transit-time report](https://github.com/MrSrsen/rpt-rs/blob/3f5beb51dd34d36c4a4326280d25f473b44889d1/tests/meridian/reports/freight/10_transit_time_analysis.rpt) is from the same MPL-2.0 source. SHA-256 `5b2cde51cf26a59458ebecc02b3879758ac032358869990c1fe84ca0a5b32bb9`. RptStudio supplies the three fictional shipment rows.

The unmodified [Meridian carrier scorecard](https://github.com/MrSrsen/rpt-rs/blob/3f5beb51dd34d36c4a4326280d25f473b44889d1/tests/meridian/reports/freight/09_carrier_scorecard.rpt) (`tests/fixtures/meridian/CarrierScorecard.rpt`) is from the same MPL-2.0 source. SHA-256 `d40cb1aecbedc5e6454b65a3db4dc336b23da0b4fa39f5b854680f8886aa6062`. [ConditionalFormatDialects.rpt](tests/fixtures/meridian/ConditionalFormatDialects.rpt) derives from that scorecard under [MPL-2.0](tests/fixtures/meridian/LICENSE), storing the group-header background color condition in Basic syntax while keeping the carrier-name font color condition in Crystal syntax; its generator is in `tests/RptStudio.Tests/ConditionalFormatTests.cs`. SHA-256 `ebb8926005b5f0e1b9f69e1361323204643fed4cf6e1da9f29c088b3605ea13a`. RptStudio supplies the two fictional carrier rows in `CarrierScorecard.json`.

The unmodified [Meridian operational manifest](https://github.com/MrSrsen/rpt-rs/blob/3f5beb51dd34d36c4a4326280d25f473b44889d1/tests/meridian/reports/freight/07_operational_manifest.rpt) is stored in `tests/fixtures/meridian/OperationalManifest.rpt` under [MPL-2.0](tests/fixtures/meridian/LICENSE). Its SHA-256 is `358f1c3dcd6183cdf444b136d1748ff423057b314c7d277c2a95ae660142a926`. RptStudio supplies the fictional date-group rows for the manifest and the fictional scorecard rows in `DateScorecards.json`.

The print regression reports `ScriptChartSeries.rpt` and `ScriptChartCategory.rpt` are derived from the [synthetic sales chart](https://github.com/MrSrsen/rpt-rs/blob/3f5beb51dd34d36c4a4326280d25f473b44889d1/tests/fixtures/reports/synthetic/chart_baseline.rpt). `ScriptRunningTotal.rpt` is a reduced version of the Meridian customer statement with a calculated operand. RptStudio modified these three fixtures and saved them with Crystal Reports. They carry the same [MPL-2.0 license](tests/fixtures/meridian/LICENSE).

The unmodified [Meridian customer statement](https://github.com/MrSrsen/rpt-rs/blob/3f5beb51dd34d36c4a4326280d25f473b44889d1/tests/meridian/reports/sales/01_customer_statement.rpt) is stored in `tests/fixtures/meridian/CustomerStatement.rpt` under [MPL-2.0](tests/fixtures/meridian/LICENSE). Its SHA-256 is `ed5e1b0a04df774edb5156cab81f9d5b6a9a98fcdf0c904ca18389eb7dbf535e`. RptStudio supplies the two fictional invoice rows in `StatementFields.json`.

The unmodified [Meridian summary functions report](https://github.com/MrSrsen/rpt-rs/blob/3f5beb51dd34d36c4a4326280d25f473b44889d1/tests/meridian/reports/probes/23_summary_ops.rpt) is stored in `tests/fixtures/meridian/SummaryFunctions.rpt` under [MPL-2.0](tests/fixtures/meridian/LICENSE). Its SHA-256 is `825f16aedb1dda209e2856654e927d95e7f7d7d19c495956184488bd7d2a0dfe`. RptStudio supplies the five fictional rows in `SummaryCustomers.json`.

The running-total print fixtures in `tests/fixtures/runningtotals` start from `src/RptStudio.Core/BlankReport.rpt` with the fictional `customer` table of the Meridian Basic syntax fixture, whose query session they keep unchanged. RptStudio added the running totals, formulas and groups with Crystal Reports and its own writer, and supplies the fictional rows in `Rows16.json` and `Rows60.json`. Each `.sap.txt` file holds the text Crystal Reports printed for its report with those rows. The fixtures carry the same [MPL-2.0 license](tests/fixtures/meridian/LICENSE).
