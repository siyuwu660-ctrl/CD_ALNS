using GurobiTimetablingResearch.ReadOnlyValidation.Application;
using GurobiTimetablingResearch.ReadOnlyValidation.Cli;

try
{
    if (args.Contains("--verify-saved-joint", StringComparer.Ordinal))
        return SavedJointValidationApplication.Run(args);
    ReadOnlyValidationOptions options = ReadOnlyValidationOptions.Parse(args);
    string command = "dotnet run --no-build -c Release --project src/GurobiTimetablingResearch.ReadOnlyValidation/GurobiTimetablingResearch.ReadOnlyValidation.csproj -- " +
                     string.Join(' ', args.Select(Quote));
    ValidationApplicationResult result = ReadOnlyValidationApplication.Run(options, command);
    Console.WriteLine($"{result.Conclusion}: {result.OutputDirectory}");
    return result.ExitCode;
}
catch (ValidationCliException exception)
{
    Console.Error.WriteLine($"CLI_ERROR: {exception.Message}");
    return 64;
}
catch (Exception exception)
{
    Console.Error.WriteLine($"VALIDATION_ERROR: {exception}");
    return 4;
}

static string Quote(string value) => value.Any(char.IsWhiteSpace) ? $"\"{value.Replace("\"", "\\\"")}\"" : value;
