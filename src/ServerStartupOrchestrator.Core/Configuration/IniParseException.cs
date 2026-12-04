namespace ServerStartupOrchestrator.Core.Configuration;

/// <summary>
/// A syntax error in an INI document, with the source line that caused it.
/// </summary>
public sealed class IniParseException : FormatException
{
    public IniParseException(int lineNumber, string message)
        : base($"INI line {lineNumber}: {message}")
    {
        LineNumber = lineNumber;
    }

    public int LineNumber { get; }
}
