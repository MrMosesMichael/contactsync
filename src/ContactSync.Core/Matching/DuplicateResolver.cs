using ContactSync.Core.Abstractions;
using Microsoft.Extensions.Logging;

namespace ContactSync.Core.Matching;

public sealed record ReviewChoice(DuplicateCandidate Candidate, MatchDecisionKind Kind);

public sealed record ResolveResult(int Merged, int NotDuplicates, IReadOnlyList<(DuplicateCandidate Candidate, string Error)> Failed);

/// <summary>
/// Records the user's duplicate review. Outlook is the source of truth, so nothing is written to Outlook: the next
/// sync adopts a merged Gmail contact as the synced copy (overwriting it with Outlook's details) or removes it if
/// the Outlook contact already has one. Gmail is backed up before that sync changes anything.
/// </summary>
public static class DuplicateResolver
{
    public static ResolveResult Apply(ISyncStateStore state, IReadOnlyList<ReviewChoice> choices, ILogger log, CancellationToken ct)
    {
        int merged = 0, notDuplicates = 0;
        var failed = new List<(DuplicateCandidate, string)>();
        foreach (var choice in choices)
        {
            ct.ThrowIfCancellationRequested();
            var c = choice.Candidate;
            try
            {
                state.SaveMatchDecision(new MatchDecision(c.Gmail.ResourceName, c.Outlook.SourceId, choice.Kind, DateTimeOffset.UtcNow));
                if (choice.Kind == MatchDecisionKind.Merge) merged++;
                else notDuplicates++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning(ex, "Couldn't save a duplicate review decision");
                failed.Add((c, ex.Message));
            }
        }
        log.LogInformation("Duplicate review: {Merged} merged, {NotDup} marked as different people, {Failed} failed", merged, notDuplicates, failed.Count);
        return new ResolveResult(merged, notDuplicates, failed);
    }
}
