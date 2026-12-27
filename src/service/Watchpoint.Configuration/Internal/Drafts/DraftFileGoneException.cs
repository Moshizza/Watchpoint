namespace Watchpoint.Configuration.Internal.Drafts;

/// <summary>A file the draft must have (<see cref="Contracts.Draft.RequiredFiles"/>) went before the draft could reference it: the write is rolled back.</summary>
internal sealed class DraftFileGoneException(Guid file) : Exception($"File {file:D} is gone.")
{
    public Guid File => file;
}
