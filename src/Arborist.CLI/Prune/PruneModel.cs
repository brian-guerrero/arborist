namespace Arborist.CLI.Prune;

/// <summary>
/// One tree in the prune review: its live git state, its auto-detected prune reason, and why
/// the review refuses to tick it when removal would lose work (AC-P2, AC-P6, AC-Q2).
/// </summary>
internal sealed class PruneTreeModel
{
    /// <summary>The grove key the tree belongs to.</summary>
    public required string Grove { get; init; }

    public required string Repo { get; init; }

    public required string Path { get; init; }

    public required string Branch { get; init; }

    public required int Ahead { get; init; }

    public required int Behind { get; init; }

    public required int DirtyFiles { get; init; }

    /// <summary>
    /// The auto-detected prune reason: empty when the tree is not a candidate, otherwise
    /// <c>merged</c>, <c>pr-closed</c>, <c>stale</c>, <c>missing</c>, or <c>unsafe</c> (AC-P1, AC-P6).
    /// </summary>
    public required string Reason { get; init; }

    /// <summary>True when git could not report on the tree in time; such a tree is always locked.</summary>
    public bool Unknown { get; init; }

    /// <summary>
    /// True when the review refuses to tick the tree: uncommitted changes, unpushed commits,
    /// or a merged branch with local commits while <c>--force-local-commits</c> is not passed.
    /// </summary>
    public required bool Locked { get; init; }

    /// <summary>Why the tree is locked, phrased for the review screen and the skip list.</summary>
    public required string LockWhy { get; init; }

    /// <summary>How to unlock the tree, phrased for the review screen; empty when there is none.</summary>
    public required string UnlockHint { get; init; }

    /// <summary>Set in the review when the user forces a locked tree (AC-P8).</summary>
    public bool Forced { get; set; }

    /// <summary>What the user confirmed to lose with a forced tree.</summary>
    public WorkAtRisk? AtRisk { get; set; }

    /// <summary>True when the tree is an auto-detected prune candidate.</summary>
    public bool Candidate => Reason.Length > 0;

    /// <summary>False while the tree has uncommitted files or unpushed commits (JSON contract).</summary>
    public bool Safe => !Unknown && DirtyFiles == 0 && Ahead == 0;
}

/// <summary>One grove in the prune review, with every tree it holds.</summary>
internal sealed class PruneGroveModel
{
    public required string Name { get; init; }

    public required string? Slug { get; init; }

    public required string Path { get; init; }

    public required List<PruneTreeModel> Trees { get; init; }
}
