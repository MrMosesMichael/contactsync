using ContactSync.Core.Abstractions;
using ContactSync.Core.Infrastructure;
using Microsoft.Extensions.Logging;

namespace ContactSync.Core.Matching;

public sealed record ReviewChoice(DuplicateCandidate Candidate, MatchDecisionKind Kind);

public sealed record ResolveResult(int Merged, int NotDuplicates, IReadOnlyList<(DuplicateCandidate Candidate, string Error)> Failed);

/// <summary>
/// Records the user's duplicate review. A merge first copies the Gmail contact's extra details into Outlook and
/// only then records the decision; the next sync adopts or removes the Gmail contact. So a failed Outlook write
/// leaves the Gmail contact untouched, and nothing is lost if the app stops halfway.
/// </summary>
public static class DuplicateResolver
{
    public static async Task<ResolveResult> ApplyAsync(
        IContactSource source,
        ISyncStateStore state,
        IReadOnlyList<ReviewChoice> choices,
        IProgress<(int Done, int Total)>? progress,
        ILogger log,
        CancellationToken ct)
    {
        int merged = 0, notDuplicates = 0, done = 0;
        var failed = new List<(DuplicateCandidate, string)>();
        foreach (var choice in choices)
        {
            ct.ThrowIfCancellationRequested();
            var c = choice.Candidate;
            try
            {
                if (choice.Kind == MatchDecisionKind.Merge && !c.Additions.IsEmpty)
                    await source.AddDetailsAsync(c.Outlook.SourceId, c.Additions, ct).ConfigureAwait(false);
                state.SaveMatchDecision(new MatchDecision(c.Gmail.ResourceName, c.Outlook.SourceId, choice.Kind, DateTimeOffset.UtcNow));
                if (choice.Kind == MatchDecisionKind.Merge) merged++;
                else notDuplicates++;
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or ReconnectRequiredException or NotConfiguredException))
            {
                log.LogWarning(ex, "Couldn't merge a duplicate into Outlook");
                failed.Add((c, ex.Message));
            }
            progress?.Report((++done, choices.Count));
        }
        log.LogInformation("Duplicate review: {Merged} merged, {NotDup} marked as different people, {Failed} failed", merged, notDuplicates, failed.Count);
        return new ResolveResult(merged, notDuplicates, failed);
    }
}
