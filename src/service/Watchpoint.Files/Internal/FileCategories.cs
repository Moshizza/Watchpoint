using System.Collections.Concurrent;
using Watchpoint.Files.Contracts;

namespace Watchpoint.Files.Internal;

internal sealed class FileCategories : IFileCategories
{
    private readonly ConcurrentDictionary<string, FileCategory> _byCode = new(StringComparer.Ordinal);

    public void Register(FileCategory category)
    {
        ArgumentNullException.ThrowIfNull(category);
        if (!_byCode.TryAdd(category.Code, category))
        {
            throw new InvalidOperationException($"File category {category.Code} is already registered.");
        }
    }

    public IReadOnlyList<FileCategory> All() => [.. _byCode.Values.OrderBy(c => c.Code, StringComparer.Ordinal)];

    public FileCategory? Find(string code) => _byCode.GetValueOrDefault(code);
}
