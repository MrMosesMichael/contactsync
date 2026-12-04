using System.Text.Json;
using ContactSync.Core.Abstractions;
using ContactSync.Core.Infrastructure;
using ContactSync.Core.Model;
using ContactSync.Hosting;
using ContactSync.Microsoft;
using ContactSync.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Kiota.Abstractions;
using Microsoft.Kiota.Abstractions.Serialization;
using Microsoft.Kiota.Serialization.Json;
using Contact = ContactSync.Core.Model.Contact;
using EmailAddress = ContactSync.Core.Model.EmailAddress;
using PhoneNumber = ContactSync.Core.Model.PhoneNumber;
using GContact = Microsoft.Graph.Models.Contact;

namespace ContactSync.Tests;

/// <summary>Foundations for writing to Outlook: the slot projection, the Graph body, the test-mode file source and state.</summary>
public sealed class OutlookWriteTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "contactsync-tests", Guid.NewGuid().ToString("N"));

    public OutlookWriteTests()
    {
        Directory.CreateDirectory(_dir);
        ApiClientBuilder.RegisterDefaultDeserializer<JsonParseNodeFactory>();
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private static Contact Big() => new()
    {
        SourceId = "people/1",
        GivenName = "Ann",
        Surname = "Lee",
        Emails = [new("a@x.com"), new("b@x.com"), new("c@x.com"), new("d@x.com")],
        Phones =
        [
            new("111 111 1111", PhoneKind.Mobile),
            new("222 222 2222", PhoneKind.Mobile),     // mobile taken → home
            new("333 333 3333", PhoneKind.Work),
            new("444 444 4444", PhoneKind.Main),
            new("555 555 5555", PhoneKind.Work),       // business full → home
            new("666 666 6666", PhoneKind.Home),       // home full → business full → overflow
            new("777 777 7777", PhoneKind.WorkFax),    // no fax slot
        ],
        Addresses =
        [
            new(AddressKind.Home, "1 Home St", "Town", null, null, null),
            new(AddressKind.Home, "2 Home St", "Town", null, null, null),  // home taken → other
            new(AddressKind.Other, "3 Other St", "Town", null, null, null), // other taken → home taken → work
        ],
        Websites = ["a.com", "b.com"],
        Birthday = new PartialDate(null, 5, 10),
        Notes = "note",
        Categories = ["Family"],
    };

    [Fact]
    public void Projection_fits_outlook_slots_and_lists_what_does_not_fit()
    {
        var p = OutlookShape.Project(Big());

        Assert.Equal(["a@x.com", "b@x.com", "c@x.com"], p.Emails.Select(e => e.Address));
        Assert.Equal(
            [("111 111 1111", PhoneKind.Mobile), ("333 333 3333", PhoneKind.Work), ("444 444 4444", PhoneKind.Work),
             ("222 222 2222", PhoneKind.Home), ("555 555 5555", PhoneKind.Home)],
            p.Phones.Select(x => (x.Number, x.Kind)));
        Assert.Equal(
            [("3 Other St", AddressKind.Work), ("1 Home St", AddressKind.Home), ("2 Home St", AddressKind.Other)],
            p.Addresses.Select(a => (a.Street, a.Kind)));
        Assert.Equal(["a.com"], p.Websites);
        Assert.Null(p.Birthday);           // Outlook can't hold a birthday without a year
        Assert.Equal("Ann Lee", p.DisplayName);

        var overflow = OutlookShape.Overflow(Big());
        Assert.Contains("Email: d@x.com", overflow);
        Assert.Contains("Phone (home): 666 666 6666", overflow);
        Assert.Contains("Phone (work fax): 777 777 7777", overflow);
        Assert.Contains("Website: b.com", overflow);
        Assert.Contains(overflow, o => o.StartsWith("Birthday without a year", StringComparison.Ordinal));

        // Idempotent, and anything that fits passes through unchanged.
        Assert.Equal(ContentHasher.Compute(p), ContentHasher.Compute(OutlookShape.Project(p)));
        Assert.Empty(OutlookShape.Overflow(p));
    }

    [Fact]
    public async Task Graph_body_read_back_is_the_projection()
    {
        var contact = Big() with { Prefix = "Dr.", Suffix = "Jr.", Nickname = "Annie", Company = "Acme", JobTitle = "CEO", Department = "Ops", Birthday = new PartialDate(1980, 5, 10) };
        var body = GraphContactMapper.ToGraphBody(contact, linkedId: "people/1");

        // What Graph would return: the same fields, plus the id and the expanded marker.
        body["id"] = "AAMk1";
        var graphJson = body.ToJsonString();
        var g = await KiotaJsonSerializer.DeserializeAsync(graphJson, GContact.CreateFromDiscriminatorValue);
        var readBack = GraphContactMapper.ToContact(g!, folderPath: null);

        var expected = OutlookShape.Project(contact);
        Assert.Equal(ContentHasher.Compute(expected), ContentHasher.Compute(readBack));
        Assert.Equal("people/1", readBack.LinkedId);
    }

    [Fact]
    public void Graph_body_clears_empty_fields_explicitly()
    {
        var body = GraphContactMapper.ToGraphBody(new Contact { SourceId = "x", GivenName = "Ann" }, linkedId: null);
        using var doc = JsonDocument.Parse(body.ToJsonString());
        var root = doc.RootElement;

        foreach (var field in new[] { "surname", "companyName", "mobilePhone", "businessHomePage", "birthday", "personalNotes" })
            Assert.Equal(JsonValueKind.Null, root.GetProperty(field).ValueKind);
        foreach (var field in new[] { "emailAddresses", "businessPhones", "homePhones", "categories" })
            Assert.Equal(0, root.GetProperty(field).GetArrayLength());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("homeAddress").GetProperty("street").ValueKind);
        // "Not linked" is an empty marker: Graph can't remove an extended property.
        Assert.Equal("", root.GetProperty("singleValueExtendedProperties")[0].GetProperty("value").GetString());
    }

    [Fact]
    public async Task Test_file_source_writes_like_outlook()
    {
        var file = Path.Combine(_dir, "outlook.json");
        await File.WriteAllTextAsync(file, """[{ "sourceId": "T1", "givenName": "Ann", "surname": "Lee", "folderPath": "Family", "folderId": "F1" }]""");
        IWritableContactSource source = new JsonFileContactSource(file);

        var created = await source.CreateAsync(Big(), linkedId: "people/1", folderId: null, default);
        Assert.Equal(ContentHasher.Compute(OutlookShape.Project(Big())), ContentHasher.Compute(created));
        Assert.Equal("people/1", created.LinkedId);

        var updated = await source.UpdateAsync("T1", new Contact { SourceId = "ignored", GivenName = "Annie", Surname = "Lee" }, "people/2", default);
        Assert.Equal(("T1", "Family", "F1", "people/2"), (updated.SourceId, updated.FolderPath, updated.FolderId, updated.LinkedId));
        Assert.Equal("Annie", updated.GivenName);

        await source.SetLinkAsync(created.SourceId, null, default);
        await source.DeleteAsync("T1", default);
        await source.DeleteAsync("T1", default); // already gone: no error

        var all = await source.ReadAllAsync(default);
        var only = Assert.Single(all);
        Assert.Equal(created.SourceId, only.SourceId);
        Assert.Null(only.LinkedId);
    }

    [Fact]
    public void Links_keep_merge_base_and_outlook_fingerprint()
    {
        var s = new SqliteStateStore(Path.Combine(_dir, "state.db"));
        s.UpsertLinks([new LinkState("o1", "people/1", "h", "g", DateTimeOffset.UtcNow, BaseJson: "{\"a\":1}", OutlookHash: "oh")]);
        var l = s.GetLinks()["o1"];
        Assert.Equal(("{\"a\":1}", "oh"), (l.BaseJson, l.OutlookHash));
    }

    [Fact]
    public void A_v3_database_upgrades_in_place()
    {
        var path = Path.Combine(_dir, "old.db");
        using (var conn = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE links (source_id TEXT PRIMARY KEY, resource_name TEXT NOT NULL, content_hash TEXT NOT NULL, etag TEXT, updated_utc TEXT NOT NULL, gmail_hash TEXT);
                CREATE TABLE kv (key TEXT PRIMARY KEY, value TEXT);
                CREATE TABLE runs (id INTEGER PRIMARY KEY AUTOINCREMENT, started_utc TEXT NOT NULL, finished_utc TEXT, mode TEXT NOT NULL, outcome TEXT, summary TEXT);
                CREATE TABLE match_decisions (gmail_resource TEXT NOT NULL, source_id TEXT NOT NULL, decision TEXT NOT NULL, decided_utc TEXT NOT NULL, PRIMARY KEY (gmail_resource, source_id));
                INSERT INTO links VALUES ('o1', 'people/1', 'h', NULL, '2026-12-01T00:00:00Z', 'g');
                PRAGMA user_version = 3;
                """;
            cmd.ExecuteNonQuery();
        }

        var l = new SqliteStateStore(path).GetLinks()["o1"];
        Assert.Equal(("people/1", "h", "g"), (l.ResourceName, l.ContentHash, l.GmailHash));
        Assert.Null(l.BaseJson);
        Assert.Null(l.OutlookHash);
    }

    [Fact]
    public void Older_settings_load_as_outlook_to_gmail()
    {
        var path = Path.Combine(_dir, "settings.json");
        File.WriteAllText(path, """{ "syncIntervalMinutes": 30, "microsoft": { "tenantId": "t" } }""");
        var s = AppSettings.Load(path);
        Assert.Equal(SyncDirection.OutlookToGmail, s.Sync.Direction);
        Assert.False(s.Sync.WritesOutlook);
        Assert.Equal(ScopeMode.All, s.Sync.OutlookScope.Mode);

        // Choices that change what a sync does change the signature; an unused conflict rule doesn't.
        var before = s.Sync.Signature();
        s.Sync.Conflicts = ConflictRule.NewestWins;
        Assert.Equal(before, s.Sync.Signature());
        s.Sync.Direction = SyncDirection.TwoWay;
        Assert.NotEqual(before, s.Sync.Signature());
    }
}
