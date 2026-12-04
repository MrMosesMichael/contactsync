using ContactSync.Core.Infrastructure;
using ContactSync.Core.Model;

namespace ContactSync.Core.Matching;

/// <summary>How a merge of two contacts that are the same person comes out.</summary>
public static class ContactMerge
{
    /// <summary>What "Merge" means with these settings: the master side's details win.</summary>
    public static MatchDecisionKind DefaultKind(SyncSettings sync) => sync.Direction switch
    {
        SyncDirection.GmailToOutlook => MatchDecisionKind.KeepGmail,
        SyncDirection.TwoWay => MatchDecisionKind.Combine,
        _ => MatchDecisionKind.KeepOutlook,
    };

    public static MatchDecisionKind Effective(MatchDecisionKind kind, SyncSettings sync) =>
        kind == MatchDecisionKind.Merge ? DefaultKind(sync) : kind;

    /// <summary>Whose single-value details (name, company, birthday…) win when combining.</summary>
    public static bool GmailFirst(SyncSettings sync, Contact outlook, Contact gmail) => sync.Direction switch
    {
        SyncDirection.GmailToOutlook => true,
        SyncDirection.TwoWay => sync.Conflicts switch
        {
            ConflictRule.PreferGmail => true,
            ConflictRule.NewestWins => (gmail.ModifiedUtc ?? DateTimeOffset.MinValue) > (outlook.ModifiedUtc ?? DateTimeOffset.MinValue),
            _ => false,
        },
        _ => false,
    };

    /// <summary>The merged details for <paramref name="kind"/> (not <see cref="MatchDecisionKind.NotDuplicate"/>).</summary>
    public static Contact Result(MatchDecisionKind kind, SyncSettings sync, Contact outlook, Contact gmail) =>
        Effective(kind, sync) switch
        {
            MatchDecisionKind.KeepOutlook => outlook,
            MatchDecisionKind.KeepGmail => gmail,
            _ => GmailFirst(sync, outlook, gmail) ? Combine(gmail, outlook) : Combine(outlook, gmail),
        };

    /// <summary>
    /// Everything <paramref name="primary"/> has, plus what only <paramref name="secondary"/> has: extra emails,
    /// phones, addresses and websites are added after the primary's, single details (name, company, birthday…)
    /// fill in only where the primary has none, and notes the primary doesn't already contain are appended.
    /// </summary>
    public static Contact Combine(Contact primary, Contact secondary)
    {
        var add = ContactAdditions.Compute(primary, secondary);
        var p = ContactNormalizer.Normalize(primary);
        return ContactNormalizer.Normalize(p with
        {
            Emails = [.. p.Emails, .. add.Emails],
            Phones = [.. p.Phones, .. add.Phones],
            Addresses = [.. p.Addresses, .. add.Addresses],
            Websites = [.. p.Websites, .. add.Websites],
            Birthday = p.Birthday ?? add.Birthday,
            GivenName = p.GivenName ?? add.GivenName,
            Surname = p.Surname ?? add.Surname,
            DisplayName = p.GivenName is null && p.Surname is null && (add.GivenName ?? add.Surname) is not null
                ? string.Join(' ', new[] { add.GivenName, add.Surname }.Where(s => s is not null))
                : p.DisplayName,
            Nickname = p.Nickname ?? add.Nickname,
            Company = p.Company ?? add.Company,
            JobTitle = p.JobTitle ?? add.JobTitle,
            Notes = add.Notes is null ? p.Notes : string.IsNullOrWhiteSpace(p.Notes) ? add.Notes : p.Notes.TrimEnd() + "\n\n" + add.Notes,
        });
    }
}
