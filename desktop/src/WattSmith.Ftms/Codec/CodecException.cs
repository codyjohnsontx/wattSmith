namespace WattSmith.Ftms.Codec;

// A payload that does not fit the characteristic's layout, or malformed hex.
public sealed class CodecException(string message) : Exception(message);
