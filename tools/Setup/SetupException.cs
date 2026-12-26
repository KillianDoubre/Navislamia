namespace Navislamia.Setup;

/// <summary>A failure the user can act on: its message is shown alone, without a stack trace.</summary>
public sealed class SetupException(string message, Exception? inner = null) : Exception(message, inner);
