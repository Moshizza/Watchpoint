namespace Watchpoint.Pipeline.Contracts;

/// <summary>How long the site keeps personal data (spec HIS §8, §12); implemented by HIS. Read on the partition workers.</summary>
public interface IPersonalDataLimit
{
    /// <summary>Gets the limit, or <see langword="null"/> while this node has not read it yet.</summary>
    TimeSpan? Limit { get; }
}
