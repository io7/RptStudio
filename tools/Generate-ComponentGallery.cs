#:project ../tests/RptStudio.Tests/RptStudio.Tests.csproj

using RptStudio.Tests;

if (args.Length is < 1 or > 7) throw new ArgumentException("Supply the gallery path and optionally the legacy archive, numeric range, linked subreport, string range, link sources and OLE objects sample paths.");
File.WriteAllBytes(args[0], ControlTests.CreateGallery());
if (args.Length >= 2) File.WriteAllBytes(args[1], LegacyArchiveTests.CreateArchive());
if (args.Length >= 3) File.WriteAllBytes(args[2], ControlTests.CreateRangeSample());
if (args.Length >= 4) File.WriteAllBytes(args[3], ControlTests.CreateLinkedSubreportSample());
if (args.Length >= 5) File.WriteAllBytes(args[4], StringRangeTests.CreateSample());
if (args.Length >= 6) File.WriteAllBytes(args[5], ControlTests.CreateLinkSourcesSample());
if (args.Length == 7) File.WriteAllBytes(args[6], OleObjectTests.CreateSample());
