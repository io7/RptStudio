using RptStudio.EditorHost;

using var input = Console.OpenStandardInput();
using var output = Console.OpenStandardOutput();
return await EditorWorker.Run(args, input, output, Console.Error);
