namespace Watchpoint.Api.Contracts;

/// <summary>
/// Registered by a module for a type of its own that its endpoints write as a text although the type has fields (a version, as <c>1.2.0</c>): the OpenAPI document
/// describes it as a string (spec API §5.7).
/// </summary>
/// <param name="Type">The type.</param>
public sealed record ApiTextType(Type Type);
