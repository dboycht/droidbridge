namespace DroidBridge.Core;

public sealed record AdbCommandResult(int ExitCode, string StandardOutput, string StandardError, bool TimedOut);

public sealed record AdbVersionInfo(string Number, string RawText);

public sealed class AdbException(string message, Exception? innerException = null)
    : Exception(message, innerException);
