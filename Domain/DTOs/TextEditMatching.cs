namespace Domain.DTOs;

// How a mount lays a text edit over a file — what its edit refuses. Declared by the backend
// (FileSystemBackendBase.EditMatching), published as `editMatching` and carried on FileSystemMount, so a judge of an
// edit that is not the mount itself (a mocked call, WriteMock) judges as the mount would.
public enum TextEditMatching
{
    // Each old text must be there, and only once unless replaceAll: the disk's text edit (TextEditTool.Apply).
    Unique,

    // Each old text must be there; its first occurrence is replaced unless replaceAll (TextEdits.Apply): the rendered
    // records, whose file is a record's rendering (schedules, watches, the print queue).
    First
}