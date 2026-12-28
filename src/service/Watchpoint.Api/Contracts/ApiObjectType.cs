namespace Watchpoint.Api.Contracts;

/// <summary>
/// Registered by a module for a type of its own that its endpoints write as a JSON object with other fields than the type has (a JSON schema, as it is written):
/// the OpenAPI document describes it as an object with any fields (spec API §5.7).
/// </summary>
/// <param name="Type">The type.</param>
public sealed record ApiObjectType(Type Type);
