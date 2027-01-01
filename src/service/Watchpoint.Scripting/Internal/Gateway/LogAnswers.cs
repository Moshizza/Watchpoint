using Watchpoint.Kernel.Results;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Scripting.Contracts;

namespace Watchpoint.Scripting.Internal.Gateway;

/// <summary>Asks for something that is done when its record is in the log (SCR §7).</summary>
internal static class LogAnswers
{
    /// <summary>How long it asks while the log does not answer.</summary>
    public static readonly TimeSpan AsksFor = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan _retry = TimeSpan.FromSeconds(1);

    /// <summary>What can be over a moment later. Any other error of the log stays as it is, such as a record that is too large, and is answered at once.</summary>
    private static readonly HashSet<string> _passing = new(StringComparer.Ordinal)
    {
        PipelineErrors.OperationNotTakenCode, PipelineErrors.OperationNotYetCode, PipelineErrors.OperationNotConfirmedCode,
        PipelineErrors.LogUnavailableCode, PipelineErrors.PartitionNotOwnedCode, PipelineErrors.FencedOutCode,
    };

    /// <summary>
    /// Asks until there is an answer, always for the same. When the time is over, or this node may not act for scripts any more, the script
    /// is told whether anything can have happened.
    /// </summary>
    /// <param name="ask">Asks once; the same id each time.</param>
    /// <param name="named">Puts a refusal in the words of scripts.</param>
    /// <param name="time">The clock.</param>
    /// <param name="ct">This node may not act for the script any more.</param>
    /// <returns>The answer.</returns>
    public static async Task<Result<T>> AskAsync<T>(Func<CancellationToken, Task<Result<T>>> ask, Func<Error, Error> named, TimeProvider time, CancellationToken ct)
    {
        using var over = new CancellationTokenSource(AsksFor, time);
        using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, over.Token);
        var mayBe = false;
        var last = PipelineErrors.OperationNotTaken();
        try
        {
            while (true)
            {
                try
                {
                    var answer = await ask(both.Token).ConfigureAwait(false);
                    if (answer.IsSuccess)
                    {
                        return answer;
                    }

                    last = answer.Error;
                }
                catch (PipelineException ex)
                {
                    last = ex.Error;
                }
                catch (OperationCanceledException)
                {
                    mayBe = true;
                    throw;
                }

                if (!_passing.Contains(last.Code.Value))
                {
                    // After an attempt that may have got through, a refusal says nothing about that one.
                    return mayBe ? Error.Unavailable(ScriptErrors.ApiNotConfirmed) : named(last);
                }

                mayBe |= last.Code.Value is not (PipelineErrors.OperationNotTakenCode or PipelineErrors.OperationNotYetCode);
                await Task.Delay(_retry, time, both.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            return mayBe ? Error.Unavailable(ScriptErrors.ApiNotConfirmed) : last;
        }
    }
}
