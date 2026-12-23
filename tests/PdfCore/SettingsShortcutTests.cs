using System.Text.RegularExpressions;
using TDPdf.Services;

/// <summary>Ctrl+comma on any keyboard layout, and a way back for every "Don't ask again".</summary>
internal static class SettingsShortcutTests
{
    public static void Run(Action<string, bool, string> Check)
    {
        Console.WriteLine("\nSettings: Ctrl+comma, and hidden prompts can be brought back");

        bool M(char typed, bool commaKey, bool ctrl = true, bool shift = false, bool alt = false) =>
            SettingsShortcut.Matches(typed, commaKey, ctrl, shift, alt);
        Check("US and German: the comma key", M(',', true), "");
        Check("a layout with the comma on another key", M(',', false), "");
        Check("a layout where comma needs Shift (Russian)", M(',', false, shift: true), "");
        Check("the comma key still works where it types a letter (Russian)", M('\u0431', true), "");
        Check("French: Shift on the comma key types ? and is the shortcut list, not Settings", !M('?', true, shift: true), "");
        Check("US: Ctrl+Shift+comma types < and does nothing", !M('<', true, shift: true), "");
        Check("a plain comma is typing", !M(',', true, ctrl: false), "");
        Check("AltGr (Ctrl+Alt) is typing", !M(',', true, alt: true), "");
        Check("other keys do not match", !M('.', false) && !M('\0', false), "");

        string settings = Source("Properties/Settings.cs"), main = Source("MainWindow.xaml.cs");
        // Every stored "don't ask again" must be written by the Settings window, or it is a one-way door.
        var hidden = Regex.Matches(settings, @"public bool (Skip\w+)").Select(m => m.Groups[1].Value).ToList();
        Check("the stored hidden prompts are found", hidden.Contains("SkipLinkConfirm") && hidden.Contains("SkipParagraphCoverPrompt"),
              string.Join(", ", hidden));
        foreach (string name in hidden)
            Check($"{name} can be undone in Settings",
                  main.Contains($"IsChecked = !TDPdf.Properties.Settings.Default.{name}")
                  && Regex.IsMatch(main, $@"Settings\.Default\.{name} = !\w+;"), "");

        string xaml = Source("MainWindow.xaml");
        Check("Ctrl+, is in the F1 list, the keyboard map and the menu",
              xaml.Contains("Text=\"Ctrl+,\"") && xaml.Contains("InputGestureText=\"Ctrl+,\"")
              && Source("MainWindow.KeyboardMapOverlay.cs").Contains("[\"Comma\"] = (\"File\", \"Settings\")"), "");
    }

    private static string Source(string relative)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, relative);
            if (File.Exists(candidate)) return File.ReadAllText(candidate);
        }
        return "";
    }
}
