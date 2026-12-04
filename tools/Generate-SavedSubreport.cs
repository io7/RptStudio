#:project ../tests/RptStudio.Tests/RptStudio.Tests.csproj

using RptStudio.Tests;

if (args.Length != 3) throw new ArgumentException("Supply the parent, child and combined report paths.");
File.WriteAllBytes(args[2], ControlTests.CreateSavedSubreport(File.ReadAllBytes(args[0]), File.ReadAllBytes(args[1])));
