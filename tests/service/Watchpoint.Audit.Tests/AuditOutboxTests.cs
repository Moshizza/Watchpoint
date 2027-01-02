using System.Diagnostics.CodeAnalysis;
using Shouldly;
using Watchpoint.Audit.Contracts;
using Xunit;

namespace Watchpoint.Audit.Tests;

/// <summary>The queue before the audit (spec AUD §2.1).</summary>
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
[Trait("layer", "U")]
[Trait("spec", "AUD")]
public sealed class AuditOutboxTests
{
    [Fact]
    public async Task AUD_U_030_A_record_is_counted_until_the_sink_has_taken_it()
    {
        var sink = new GatedSink();
        await using var outbox = new AuditOutbox(sink, TimeProvider.System, _ => { }, (_, _) => { });
        var record = new AuditRecord(new AuditAction("audit.exported"), AuditOutcome.Success, AuditActor.System("test"), [], null, null);

        // Many times: it goes from the queue to the writer at a moment that nobody sees.
        var missed = 0;
        for (var i = 0; i < 20_000; i++)
        {
            outbox.Add(record);
            do
            {
                missed += outbox.Waiting == 1 ? 0 : 1;
            }
            while (!sink.Entered.Wait(0, TestContext.Current.CancellationToken));

            sink.Gate.Release();
            SpinWait.SpinUntil(() => outbox.Waiting == 0);
        }

        missed.ShouldBe(0);
    }

    private sealed class GatedSink : IAuditSink
    {
        public SemaphoreSlim Entered { get; } = new(0);

        public SemaphoreSlim Gate { get; } = new(0);

        public async ValueTask WriteAsync(AuditRecord record, CancellationToken ct = default)
        {
            Entered.Release();
            await Gate.WaitAsync(ct).ConfigureAwait(false);
        }
    }
}
