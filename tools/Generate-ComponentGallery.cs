#:project ../tests/RptStudio.Tests/RptStudio.Tests.csproj

using RptStudio.Tests;

if (args.Length is < 1 or > 3) throw new ArgumentException("Supply the gallery path and optionally the legacy archive and range sample paths.");
File.WriteAllBytes(args[0], ControlTests.CreateGallery());
if (args.Length >= 2) File.WriteAllBytes(args[1], LegacyArchiveTests.CreateArchive());
if (args.Length == 3) File.WriteAllBytes(args[2], ControlTests.CreateRangeSample());
