using System.ComponentModel;

namespace RestoreGuard.Core;

/// <summary>
/// An owner-accepted finding that must not be reported (see docs/known-exceptions.md).
/// Suppressions are first-class: the active list is always rendered in the report,
/// and a suppression whose premise no longer holds must fail loud, not silently hide.
/// </summary>
public sealed record Suppression(
    [Description("The finding's host, exactly as the report shows it.")]
    string Host,
    [Description("The finding's service, exactly as the report shows it.")]
    string Service,
    [Description("The finding's rule id, for example db-backup/uncovered.")]
    string RuleId,
    [Description("Why the owner accepts this risk, in the owner's words.")]
    string Reason,
    [Description("The day the owner decided.")]
    DateOnly DecidedOn,
    [Description("Review date. After it the finding comes back.")]
    DateOnly? Expires = null,
    [Description("What should reopen the decision.")]
    string? RetriggerCondition = null)
{
    public bool Matches(Finding finding, DateOnly today) =>
        (Expires is null || today <= Expires)
        && string.Equals(Host, finding.Host, StringComparison.OrdinalIgnoreCase)
        && string.Equals(Service, finding.Service, StringComparison.OrdinalIgnoreCase)
        && string.Equals(RuleId, finding.RuleId, StringComparison.OrdinalIgnoreCase);
}
