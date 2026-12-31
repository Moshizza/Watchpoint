namespace Watchpoint.Testing.Logging;

/// <summary>The log of a node that a test started, whichever way: in its own process or in that of the test.</summary>
public interface INodeLog
{
    /// <summary>Gets what the heading above the lines says.</summary>
    string LogName { get; }

    /// <summary>The lines the node wrote last, oldest first. Also after the node stopped.</summary>
    /// <param name="count">How many entries at most.</param>
    /// <returns>The lines.</returns>
    IReadOnlyList<string> LastLines(int count);
}
