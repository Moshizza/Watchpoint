using System.Data.Common;
using Watchpoint.Automations.Contracts;
using Watchpoint.Automations.Internal.Control;
using Watchpoint.Automations.Internal.Document;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Automations.Internal.Engine;

/// <summary>
/// The steps with cameras (spec AUT §7.8). A picture or a bookmark has no id that a second request could be known by, so an engine that takes over a step under way does
/// not repeat it. What is shown on screens is one record of the log: the first one counts.
/// </summary>
/// <param name="finder">Finds the cameras.</param>
/// <param name="signedIn">Who is there to see them.</param>
/// <param name="effects">Takes the pictures and sets the bookmarks; asked for at the first use.</param>
/// <param name="runs">The runs.</param>
/// <param name="journal">Their log.</param>
/// <param name="time">The clock.</param>
internal sealed class CameraSteps(CameraFinder finder, SignedIn signedIn, Func<IAutomationEffects> effects, RunStore runs, RunJournal journal, TimeProvider time)
{
    /// <summary>How long a camera may take.</summary>
    public static readonly TimeSpan Within = TimeSpan.FromSeconds(30);

    /// <summary>Does what a step asks of cameras.</summary>
    /// <param name="own">The automation.</param>
    /// <param name="run">The run.</param>
    /// <param name="current">The step.</param>
    /// <param name="request">What it asks.</param>
    /// <param name="inherited">Whether an engine before this one started the step.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The result.</returns>
    public async Task<StepResult> DoAsync(Automation own, AutomationRunId run, StepUnderWay current, EffectRequest.OnCameras request, bool inherited, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(own);
        ArgumentNullException.ThrowIfNull(current);
        if (request is EffectRequest.Show show)
        {
            return await ShowAsync(own, run, current, show, ct).ConfigureAwait(false);
        }

        if (inherited)
        {
            return new StepResult(0, 0, AutomationErrors.StepOutcomeUnknown);
        }

        var found = finder.Find(request, own.Identity);
        if (found.Allowed.Count + found.Refused.Count == 0)
        {
            return new StepResult(0, 0, AutomationErrors.StepNoCamera);
        }

        // All at the same time: they are to show the same moment.
        var done = await Task.WhenAll(found.Allowed.Select(c => OneAsync(c.Id, own, run, current, request, ct))).ConfigureAwait(false);
        var worked = done.Where(d => d.Error is null).ToList();
        Dictionary<string, WpValue> values = new(StringComparer.Ordinal)
        {
            [request is EffectRequest.Photograph ? "taken" : "marked"] = WpValue.Int(worked.Count),
            ["failed"] = WpValue.Int(done.Length - worked.Count + found.Refused.Count),
        };
        if (worked.Any(d => d.Picture is not null))
        {
            values[RunPictures.Key] = WpValue.String(RunPictures.Write(worked.Select(d => (d.Camera, d.Picture!.Value))));
        }

        return new StepResult(0, 0, done.FirstOrDefault(d => d.Error is not null).Error ?? (found.Refused.Count > 0 ? AutomationErrors.IdentityMissingRights : null)) { Values = values };
    }

    private async Task<(DeviceId Camera, FileId? Picture, string? Error)> OneAsync(DeviceId camera, Automation own, AutomationRunId run, StepUnderWay current, EffectRequest.OnCameras request,
        CancellationToken ct)
    {
        try
        {
            if (request is EffectRequest.Mark mark)
            {
                var marked = await effects().SetBookmarkAsync(new BookmarkToSet(camera, current.At, mark.Text, run, own.Identity), ct).WaitAsync(Within, time, ct).ConfigureAwait(false);
                return (camera, null, marked.IsSuccess ? null : marked.Error.Code.Value);
            }

            var taken = await effects().TakePictureAsync(new PictureToTake(camera, run, own.Identity, ((EffectRequest.Photograph)request).Alarm), ct).WaitAsync(Within, time, ct).ConfigureAwait(false);
            return taken.TryGetValue(out var file, out var error) ? (camera, file, null) : (camera, null, error.Code.Value);
        }
        catch (TimeoutException)
        {
            return (camera, null, AutomationErrors.StepTimedOut);
        }
        catch (Exception ex) when (ex is PipelineException or StorageException or DbException)
        {
            return (camera, null, AutomationErrors.StepEffectUnknown);
        }
    }

    private async Task<StepResult> ShowAsync(Automation own, AutomationRunId run, StepUnderWay current, EffectRequest.Show show, CancellationToken ct)
    {
        if (runs.ShownBy(run, current.Number) is null)
        {
            var until = current.At + show.Duration;
            if (time.GetUtcNow() >= until)
            {
                return new StepResult(0, 0, AutomationErrors.StepOutcomeUnknown);
            }

            var found = finder.Find(show, own.Identity);
            if (!finder.MayShow(own.Identity) || (found.Allowed.Count == 0 && found.Refused.Count > 0))
            {
                return new StepResult(0, 0, AutomationErrors.IdentityMissingRights);
            }

            // A text alone still tells people something.
            if (found.Allowed.Count == 0 && show.Text.Length == 0)
            {
                return new StepResult(0, 0, AutomationErrors.StepNoCamera);
            }

            await journal.AppendAsync(AutomationRecords.ScreensShown,
                new ScreensShownBody(run, current.Number, own.Id, show.Text, [.. found.Allowed.Select(c => c.Id)], show.To, current.At, until, signedIn.Reached(show.To)), own.Id, run, ct).ConfigureAwait(false);
        }

        return new StepResult(0, 0, null)
        {
            Values = new Dictionary<string, WpValue>(StringComparer.Ordinal) { ["reached"] = WpValue.Int(runs.ShownBy(run, current.Number)?.Reached ?? 0) },
        };
    }
}

/// <summary>The pictures of a step as text: the camera and the file of each.</summary>
internal static class RunPictures
{
    /// <summary>The name of the value that has them. A flow cannot ask for it.</summary>
    public const string Key = "pictures";

    /// <summary>Writes them.</summary>
    /// <param name="pictures">The pictures.</param>
    /// <returns>The text.</returns>
    public static string Write(IEnumerable<(DeviceId Camera, FileId File)> pictures) => string.Join(',', pictures.Select(p => $"{p.Camera.Value:N}:{p.File.Value:N}"));

    /// <summary>Reads them.</summary>
    /// <param name="text">The text.</param>
    /// <returns>The pictures.</returns>
    public static IReadOnlyList<(DeviceId Camera, FileId File)> Read(string? text) => string.IsNullOrEmpty(text) ? []
        : [.. text.Split(',').Select(p => p.Split(':')).Select(p => (DeviceId.From(Guid.ParseExact(p[0], "N")), FileId.From(Guid.ParseExact(p[1], "N"))))];
}
