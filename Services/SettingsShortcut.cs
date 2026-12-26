namespace TDPdf.Services
{
    /// <summary>
    /// Ctrl+comma opens Settings. The comma is not on the same key everywhere, so the character the key
    /// types decides, with the US comma key as a second way in. Pure; MainWindow.TryPunctuationShortcut
    /// feeds it.
    /// </summary>
    public static class SettingsShortcut
    {
        /// <param name="typed">What the key types on the current layout with Shift as it is held.</param>
        /// <param name="isCommaKey">The key Windows calls the comma key, whatever is printed on it.</param>
        public static bool Matches(char typed, bool isCommaKey, bool ctrl, bool shift, bool alt)
        {
            // Ctrl+Alt is how AltGr arrives, and AltGr types characters.
            if (!ctrl || alt) return false;
            // With Shift the comma key is another chord. On a French keyboard it types "?", and
            // Ctrl+? is the shortcut list, so only the typed character may match then.
            return typed == ',' || (isCommaKey && !shift);
        }
    }
}
