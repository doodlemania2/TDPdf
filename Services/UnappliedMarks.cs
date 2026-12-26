namespace TDPdf.Services
{
    /// <summary>
    /// What TDPdf says before redaction marks that were never applied are thrown away. Someone who marked
    /// a page may believe the content is gone, so every wording states that it is still in the file.
    /// </summary>
    internal static class UnappliedMarks
    {
        private static string Count(int marks) => $"{marks} redaction mark{(marks == 1 ? " that was" : "s that were")} not applied";
        private const string StillThere = "The marked content was not removed: it is still in the file, and the marks will be lost. " +
            "To remove it, press Cancel, choose the Redact tool, then Redact Permanently.";

        /// <summary>The question before closing one tab, or null when there is nothing to lose.</summary>
        internal static (string Text, string Accept)? ClosingTab(string name, bool unsaved, int marks) =>
            marks > 0
                ? ($"\"{name}\" has {(unsaved ? "unsaved changes and " : "")}{Count(marks)}.\n\n{StillThere}",
                   unsaved ? "Close Without Saving" : "Close Without Redacting")
                : unsaved ? ($"\"{name}\" has unsaved changes.", "Close Without Saving") : null;

        /// <summary>The question before closing the window, or null when there is nothing to lose.</summary>
        internal static (string Text, string Accept)? ClosingWindow(int unsavedFiles, int markedFiles, int marks)
        {
            if (marks > 0)
            {
                string where = markedFiles == 1 ? "" : $" in {markedFiles} open files";
                string unsaved = unsavedFiles == 0 ? "" : unsavedFiles == 1 ? "unsaved changes and " : $"unsaved changes in {unsavedFiles} open files and ";
                return ($"You have {unsaved}{Count(marks)}{where}.\n\n{StillThere}",
                        unsavedFiles > 0 ? "Close Without Saving" : "Close Without Redacting");
            }
            return unsavedFiles switch
            {
                0 => null,
                1 => ("You have unsaved changes. Close TDPdf without saving?", "Close Without Saving"),
                _ => ($"You have unsaved changes in {unsavedFiles} open files. Close TDPdf without saving?", "Close Without Saving"),
            };
        }

        /// <summary>The question before a tab moves to another window, which does not take marks along.</summary>
        internal static string MovingTab(string name, int marks) =>
            $"\"{name}\" has {Count(marks)}.\n\nMarks do not move to another window. {StillThere}";
    }
}
