namespace LoginServer.Soe;

/// <summary>
/// A datagram could not be parsed. Always caught at the receive loop and logged: one bad
/// packet must never take the server down.
/// </summary>
internal sealed class SoeFormatException(string message) : Exception(message);
