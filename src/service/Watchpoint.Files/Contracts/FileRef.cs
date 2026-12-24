using Watchpoint.Kernel.Ids;

namespace Watchpoint.Files.Contracts;

/// <summary>An entity that uses a file.</summary>
/// <param name="File">The file.</param>
/// <param name="OwnerModule">The module of the entity.</param>
/// <param name="EntityType">The entity type.</param>
/// <param name="EntityId">The entity.</param>
/// <param name="Role">What the file is to the entity, e.g. <c>background</c>.</param>
public sealed record FileRef(FileId File, string OwnerModule, string EntityType, Guid EntityId, string? Role = null);
