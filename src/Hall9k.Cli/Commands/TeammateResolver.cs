using Hall9k.Connectors.Identity;
using Hall9k.Domain.Features.Trust;
using Hall9k.Domain.Shared.Exceptions;
using Marten;

namespace Hall9k.Cli.Commands;

/// <summary>
/// Names a member of one project by their owner root fingerprint, from the project's own member
/// labels (<see cref="ProjectMemberLabels"/>): the fingerprint itself, a display name or declared
/// login, or a fragment of either that names exactly one member. A teammate's owner id never replicates
/// to this node, so the fingerprint is the one name every node agrees on. An ambiguous or unknown name
/// is refused with the candidates rather than guessed at.
/// <para>
/// An exact name gets no preference over a fragment: display names and logins are self-declared in
/// each member's own node.yaml, so a member could declare a name another member is known by and win
/// the match outright. A name that any other member's labels also contain is refused as ambiguous,
/// and the fingerprint settles it.
/// </para>
/// </summary>
internal static class TeammateResolver
{
    public static async Task<ProjectMemberLabel> ResolveAsync(
        IQuerySession session, Guid projectId, string nameOrFingerprint, CancellationToken cancellationToken)
    {
        ProjectMemberLabels? labels = await session.LoadAsync<ProjectMemberLabels>(projectId, cancellationToken);
        return Match(labels?.Labels ?? [], nameOrFingerprint);
    }

    internal static ProjectMemberLabel Match(IReadOnlyList<ProjectMemberLabel> members, string nameOrFingerprint)
    {
        string wanted = nameOrFingerprint.Trim();
        if (NodeKeyStore.IsFingerprint(wanted))
        {
            return members.FirstOrDefault(member => member.RootFingerprint == wanted)
                ?? throw new DomainNotFoundException(
                    $"No member of this project has the root fingerprint {wanted}. h9k project members lists them.");
        }

        IReadOnlyList<ProjectMemberLabel> matches = [.. members.Where(member => Names(member)
            .Any(name => name.Contains(wanted, StringComparison.OrdinalIgnoreCase)))];

        return matches switch
        {
            [ProjectMemberLabel single] => single,
            [] => throw new DomainNotFoundException(
                $"No member of this project is named '{wanted}'. Name them by display name, GitHub login, or root "
                + "fingerprint; h9k project members lists them."),
            _ => throw new DomainValidationException(
                $"'{wanted}' names more than one member of this project: "
                + string.Join(", ", matches.Select(Describe))
                + ". Name one by their root fingerprint."),
        };
    }

    private static IEnumerable<string> Names(ProjectMemberLabel member)
    {
        if (member.DisplayName.HasValue)
        {
            yield return member.DisplayName.Value;
        }

        if (member.DeclaredLogin.IsNotBlank())
        {
            yield return member.DeclaredLogin;
        }
    }

    private static string Describe(ProjectMemberLabel member) =>
        $"{string.Join(" / ", Names(member))} ({member.RootFingerprint})";
}
