using ContactSync.Core.Abstractions;
using ContactSync.Core.Matching;
using ContactSync.Storage;

namespace ContactSync.Tests;

public sealed class StorageTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "contactsync-tests", Guid.NewGuid().ToString("N"));

    public StorageTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public void Match_decisions_round_trip_and_a_gmail_contact_merges_once()
    {
        var s = new SqliteStateStore(Path.Combine(_dir, "state.db"));
        var t = DateTimeOffset.UtcNow;
        s.SaveMatchDecision(new MatchDecision("people/1", "o1", MatchDecisionKind.Merge, t));
        s.SaveMatchDecision(new MatchDecision("people/1", "o9", MatchDecisionKind.NotDuplicate, t));
        s.SaveMatchDecision(new MatchDecision("people/1", "o2", MatchDecisionKind.Merge, t)); // replaces the o1 merge

        var all = s.GetMatchDecisions().OrderBy(d => d.SourceId).ToList();
        Assert.Equal([("o2", MatchDecisionKind.Merge), ("o9", MatchDecisionKind.NotDuplicate)], all.Select(d => (d.SourceId, d.Kind)));

        s.RemoveMatchDecisions([new MatchKey("people/1", "o2")]);
        Assert.Equal("o9", Assert.Single(s.GetMatchDecisions()).SourceId);
        s.ClearMatchDecisions();
        Assert.Empty(s.GetMatchDecisions());
    }

    [Fact]
    public void Links_upsert_and_remove()
    {
        var s = new SqliteStateStore(Path.Combine(_dir, "state.db"));
        s.UpsertLinks([new LinkState("o1", "people/1", "h1", "e1", DateTimeOffset.UtcNow)]);
        s.UpsertLinks([new LinkState("o1", "people/1", "h2", "e2", DateTimeOffset.UtcNow), new LinkState("o2", "people/2", "h", null, DateTimeOffset.UtcNow)]);

        var links = s.GetLinks();
        Assert.Equal(2, links.Count);
        Assert.Equal("h2", links["o1"].ContentHash);
        Assert.Null(links["o2"].GmailHash);

        s.RemoveLinksByResourceName(["people/1"]);
        Assert.False(s.GetLinks().ContainsKey("o1"));
    }

    [Fact]
    public void State_survives_reopen_and_migrations_are_idempotent()
    {
        var path = Path.Combine(_dir, "state.db");
        var s1 = new SqliteStateStore(path);
        s1.SetValue("k", "v");
        var run = s1.StartRun("Apply");
        s1.FinishRun(run, "Applied", "create 1");

        var s2 = new SqliteStateStore(path);
        Assert.Equal("v", s2.GetValue("k"));
        Assert.Equal("Applied", s2.GetRecentRuns(1)[0].Outcome);

        s2.SetValue("k", null);
        Assert.Null(s2.GetValue("k"));
    }

    [Fact]
    public void Secret_store_round_trips_and_lists()
    {
        var store = new FileSecretStore(Path.Combine(_dir, "secrets"));
        store.Set("google.TokenResponse.user", "{\"refresh_token\":\"x\"}");
        Assert.Equal("{\"refresh_token\":\"x\"}", store.Get("google.TokenResponse.user"));
        Assert.Contains("google.TokenResponse.user", store.List("google."));
        store.Delete("google.TokenResponse.user");
        Assert.Null(store.Get("google.TokenResponse.user"));
    }
}
