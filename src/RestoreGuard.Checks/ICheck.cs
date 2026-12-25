using RestoreGuard.Core;
using RestoreGuard.Core.Model;

namespace RestoreGuard.Checks;

/// <summary>
/// One deterministic rule: inventory in, findings out. No I/O, no clock, no LLM —
/// everything a rule needs must already be in the model so rules stay golden-file testable.
/// </summary>
public interface ICheck
{
    string RuleId { get; }

    IEnumerable<Finding> Evaluate(LabInventory inventory);

    /// <summary>
    /// The names this rule's findings can have besides services, compose projects and storage.
    /// Without them, a suppression for one of these counts as a dead entry while all is well.
    /// </summary>
    IEnumerable<(string Host, string Service)> Targets(LabInventory inventory) => [];
}
