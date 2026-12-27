namespace Watchpoint.Configuration.Contracts;

/// <summary>What an import did with the files of its bundle, for the audit trail.</summary>
/// <param name="Stored">Files stored.</param>
/// <param name="Reused">Files the site had already.</param>
public sealed record ImportedFiles(int Stored, int Reused);
