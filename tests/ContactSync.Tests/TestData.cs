using ContactSync.Core.Abstractions;
using ContactSync.Core.Model;
using ContactSync.Core.Planning;

namespace ContactSync.Tests;

internal static class TestData
{
    public static Contact Person(string id, string given, string surname, string? email = null, string? phone = null, string? folder = null) => new()
    {
        SourceId = id,
        GivenName = given,
        Surname = surname,
        DisplayName = $"{given} {surname}",
        FolderPath = folder,
        Emails = email is null ? [] : [new EmailAddress(email)],
        Phones = phone is null ? [] : [new PhoneNumber(phone, PhoneKind.Mobile)],
    };

    /// <summary>A managed Gmail copy of an Outlook contact, as if ContactSync had written it.</summary>
    public static TargetContact Managed(Contact source, string resourceName, string etag = "e1", string? hashOverride = null) =>
        new(resourceName, etag, source.SourceId, hashOverride ?? ContentHasher.Compute(source), source with { SourceId = resourceName });

    public static TargetContact GmailOnly(string resourceName, string given, string surname, string? phone = null) =>
        new(resourceName, "g1", null, null, Person(resourceName, given, surname, phone: phone));

    public static Dictionary<string, LinkState> NoLinks() => new();

    public static readonly SafetyOptions Safety = new();
}
