namespace MiniKv;

/// <summary>The file is damaged in a way that an interrupted write cannot explain.</summary>
public sealed class CorruptDataException(string message) : IOException(message);
