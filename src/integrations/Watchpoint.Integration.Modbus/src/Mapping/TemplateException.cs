namespace Watchpoint.Integration.Modbus.Mapping;

/// <summary>A template says something that cannot be right.</summary>
/// <param name="expected">What is expected instead, and where.</param>
public sealed class TemplateException(string expected) : Exception(expected);
