using Microsoft.Extensions.Time.Testing;
using NATS.Client.JetStream.Models;
using Shouldly;
using Watchpoint.Pipeline.Internal.Log;
using Watchpoint.Pipeline.Internal.Nats;
using Xunit;

namespace Watchpoint.Pipeline.Tests;

/// <summary>Which server's view of a stream the replays trust (spec PIP §5.4).</summary>
[Trait("layer", "U")]
[Trait("spec", "PIP")]
public sealed class StreamLeaderTests
{
    [Theory]
    [InlineData("n0", new[] { 0.5, 0.5 }, true, "a healthy leader")]
    [InlineData("n0", new[] { 0.5, 600.0 }, true, "one of three servers is down")]
    [InlineData("n0", new[] { 4.0, 600.0 }, false, "a former leader that was cut off")]
    [InlineData("n0", new[] { 0.0, 0.0 }, false, "a leader that has not heard from anybody yet")]
    [InlineData("", new[] { 0.5, 0.5, 0.5 }, false, "no leader")]
    [InlineData(null, new[] { 0.5, 0.5, 0.5 }, false, "no leader")]
    [InlineData("n0", new double[0], true, "one replica")]
    public void PIP_U_067_Only_a_leader_in_contact_with_the_majority_counts(string? leader, double[] silentSeconds, bool expected, string because)
    {
        var cluster = new ClusterInfo
        {
            Leader = leader,
            Replicas = [.. silentSeconds.Select((s, i) => new PeerInfo { Name = "n" + (i + 1), Active = TimeSpan.FromSeconds(s) })],
        };
        NatsLogBroker.IsFromLeader(cluster).ShouldBe(expected, because);
    }

    [Fact]
    public void PIP_U_067_A_server_without_a_cluster_is_its_own_leader() => NatsLogBroker.IsFromLeader(null).ShouldBeTrue();

    /// <summary>
    /// A former leader that is back notes the contact before it reads what the other says (that there is a new leader): that one answer looks
    /// like the one of a leader. It must not give its old end.
    /// </summary>
    [Fact]
    public async Task PIP_U_132_A_former_leader_that_is_back_and_has_not_stepped_down_yet_does_not_give_its_old_end()
    {
        var old = _started;
        var answers = new Answers(
            (Info("n2", old, 200, 0.001, 9), 0), // back, in contact, not stepped down yet
            (Info("n0", old.AddSeconds(8), 400, 0.3, 9), 0.1));

        await Should.ThrowAsync<BrokerUnavailableException>(answers.ConfirmedAsync);
    }

    [Fact]
    public async Task PIP_U_132_Contact_after_the_answer_counts_only_when_the_leader_still_leads_after_it()
    {
        var answers = new Answers(
            (Info("n2", _started, 200, 3.9, 9), 0), // cut off, not long enough to say so
            (Info("n2", _started, 200, 0.001, 9), 0.5), // the first word of another server: it says that there is a new leader
            (Info("n0", _started.AddSeconds(8), 400, 0.3, 9), 0));

        await Should.ThrowAsync<BrokerUnavailableException>(answers.ConfirmedAsync);
        answers.Asked.ShouldBe(3);
    }

    [Fact]
    public async Task PIP_U_132_The_first_answer_counts_when_the_same_leader_heard_from_the_others_after_it()
    {
        var answers = new Answers(
            (Info("n0", _started, 400, 0.6, 9), 0),
            (Info("n0", _started, 401, 0.7, 9), 0.1), // heard before the first answer
            (Info("n0", _started, 402, 0.05, 9), 0.4),
            (Info("n0", _started, 403, 0.06, 9), 0));

        (await answers.ConfirmedAsync()).State.LastSeq.ShouldBe(400UL);
        answers.Asked.ShouldBe(4);
    }

    [Fact]
    public async Task PIP_U_132_One_server_is_asked_once()
    {
        var answers = new Answers((new StreamInfo { Config = new StreamConfig(), State = new StreamState { LastSeq = 7 } }, 0));

        (await answers.ConfirmedAsync()).State.LastSeq.ShouldBe(7UL);
        answers.Asked.ShouldBe(1);
    }

    private static readonly DateTimeOffset _started = new(2026, 12, 26, 3, 0, 0, TimeSpan.Zero);

    private static StreamInfo Info(string leader, DateTimeOffset since, ulong last, params double[] silentSeconds) => new()
    {
        Config = new StreamConfig(),
        State = new StreamState { LastSeq = last },
        Cluster = new ClusterInfo
        {
            Leader = leader,
            LeaderSince = since,
            Replicas = [.. silentSeconds.Select(s => new PeerInfo { Name = "other", Active = TimeSpan.FromSeconds(s) })],
        },
    };

    /// <summary>Answers in a row, each so many seconds after the one before.</summary>
    private sealed class Answers(params (StreamInfo Info, double After)[] script)
    {
        private readonly FakeTimeProvider _time = new();

        public int Asked { get; private set; }

        public async Task<StreamInfo> ConfirmedAsync()
        {
            var confirmed = NatsLogBroker.ConfirmedAsync(_ => Task.FromResult(Next()), "WP_LOG", _time, TestContext.Current.CancellationToken);
            while (!confirmed.IsCompleted)
            {
                _time.Advance(TimeSpan.FromSeconds(script[Asked].After));
            }

            return await confirmed;
        }

        private StreamInfo Next() => script[Asked++].Info;
    }
}
