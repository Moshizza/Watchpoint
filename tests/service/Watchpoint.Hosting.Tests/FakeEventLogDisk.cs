using Watchpoint.Host.Nats;

namespace Watchpoint.Hosting.Tests;

internal sealed class FakeEventLogDisk : IEventLogDisk
{
    public List<string> Done { get; } = [];

    public long Free { get; set; } = 100_000L * 1024 * 1024;

    public string? Error { get; set; }

    public bool Answers { get; set; } = true;

    public bool Turn { get; set; } = true;

    public bool MakeFails { get; set; }

    public Action? OnRestart { get; set; }

    public long FreeBytes => Free;

    public long MarginBytes => 512L * 1024 * 1024;

    public bool HasMargin { get; set; }

    public Exception? NotMeasured => null;

    public void Tidy()
    {
    }

    public void MakeMargin()
    {
        if (MakeFails)
        {
            throw new IOException("full");
        }

        Done.Add("make");
        HasMargin = true;
    }

    public void GiveMarginBack()
    {
        Done.Add("give back");
        HasMargin = false;
        Free += MarginBytes;
    }

    public Task<EventLogWriting> AskAsync(CancellationToken ct) => Task.FromResult(new EventLogWriting(Answers, Error));

    public Task<bool> IsTurnAsync(CancellationToken ct) => Task.FromResult(Turn);

    public Task RestartAsync(CancellationToken ct)
    {
        Done.Add("restart");
        OnRestart?.Invoke();
        return Task.CompletedTask;
    }
}
