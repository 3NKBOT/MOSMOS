namespace MOSMOS.Models;

/// <summary>Lifecycle of one tracked workspace change.</summary>
public enum FileChangeStatus
{
    /// <summary>Recorded but not yet applied to disk.</summary>
    Pending,

    /// <summary>The change was written to disk.</summary>
    Applied,

    /// <summary>The written content was re-read from disk and matched the recorded hash.</summary>
    Verified,

    /// <summary>A destructive operation was refused by the user or by policy; the disk was not modified.</summary>
    Rejected,

    /// <summary>The change was undone and the original content restored.</summary>
    RolledBack,

    /// <summary>The file on disk no longer matches the recorded baseline or result; the change is unresolved.</summary>
    Conflict,
}
