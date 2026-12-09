namespace Fundoo.Notes.Domain.Common;

public class ModerationStats
{
    public int TotalNotes { get; set; }
    public int ArchivedNotes { get; set; }
    public int TrashedNotes { get; set; }
    public int TotalCollaborations { get; set; }
}
