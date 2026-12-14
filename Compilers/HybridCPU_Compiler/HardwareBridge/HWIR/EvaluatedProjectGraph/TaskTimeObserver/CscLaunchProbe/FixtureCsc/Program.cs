using System.Text.Json;

var capturePath = Environment.GetEnvironmentVariable("CW_CSC_FIXTURE_CAPTURE")
    ?? throw new InvalidOperationException("CW_CSC_FIXTURE_CAPTURE missing");
var exitText = Environment.GetEnvironmentVariable("CW_CSC_FIXTURE_EXIT_CODE") ?? "0";
if (!int.TryParse(exitText, out var exitCode))
    throw new InvalidOperationException("CW_CSC_FIXTURE_EXIT_CODE invalid");
var standardInput = Environment.GetEnvironmentVariable("CW_CSC_FIXTURE_READ_STDIN") == "1"
    ? Console.ReadLine()
    : null;
var generatedOutputFile = Environment.GetEnvironmentVariable("CW_CSC_FIXTURE_GENERATED_OUTPUT_FILE");
if (generatedOutputFile is not null)
{
    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(generatedOutputFile))!);
    File.WriteAllText(generatedOutputFile,
        Environment.GetEnvironmentVariable("CW_CSC_FIXTURE_GENERATED_OUTPUT_TEXT") ?? "fixture generated source\n");
}

File.WriteAllText(capturePath, JsonSerializer.Serialize(new
{
    pid = Environment.ProcessId,
    currentDirectory = Environment.CurrentDirectory,
    arguments = args,
    standardInput
}));
Console.WriteLine("CscLaunchProbe fixture stdout");
Console.Error.WriteLine("CscLaunchProbe fixture stderr");
return exitCode;
