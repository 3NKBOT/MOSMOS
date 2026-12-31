namespace MOSMOS.Models;

/// <summary>What a recorded change did to a workspace file.</summary>
public enum FileChangeOperation
{
    Create,
    Write,
    Edit,
    ReplaceText,
    Delete,
    EditorSave,
    Rollback,
    CheckpointRestore,
}
