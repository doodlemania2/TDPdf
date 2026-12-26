using System.Text.RegularExpressions;
using TDPdf.Services;

/// <summary>
/// The keyboard after an operation that disables the window. WPF does not run here, so its rule is
/// modelled from its source (KeyboardDevice.ReevaluateFocusCallback): a check, queued when the focused
/// element is disabled, moves the focus to the nearest ancestor that can have it, else to the window,
/// else to nothing; and with the focus on nothing no key press is delivered.
/// </summary>
internal static class BusyFocusTests
{
    private sealed class Item(string name) { internal string Name = name; internal bool InWindow = true; }

    private sealed class Keyboard(Item window)
    {
        internal Item? Focus;
        internal bool WindowEnabled = true;
        private bool _checkQueued;
        internal void Enable(bool on) { WindowEnabled = on; _checkQueued |= !on && Focus is not null; }
        internal void RunQueuedCheck()
        {
            if (!_checkQueued || Focus is null) return;
            _checkQueued = false;
            if (!WindowEnabled) Focus = null;
            else if (!Focus.InWindow) Focus = window;
        }
    }

    public static void Run(Action<string, bool, string> Check)
    {
        Console.WriteLine("\n== The keyboard after an operation that disabled the window ==");
        foreach (bool lost in new[] { true, false })
            foreach (bool removed in new[] { true, false })
            {
                string how = $"{(lost ? "the check comes during the operation" : "the check comes after it")}, the focused control {(removed ? "is gone" : "is still there")}";
                Check($"{how}: a shortcut works", Operation(lost, removed, fix: true) is { } f && f.Name == (removed ? "window" : "button"),
                      Operation(lost, removed, fix: true)?.Name ?? "nothing");
                if (lost) Check($"{how}, control: without the fix the keyboard is dead", Operation(lost, removed, fix: false) is null, "");
            }

        Item w = new("window"), other = new("other");
        var keeper = new BusyFocus<Item>();
        keeper.Begin(null);
        Check("nothing had the focus before: the window gets it", keeper.End(null, true, w, _ => true) == w, "");
        keeper.Begin(other);
        Check("a focus that was not lost is left alone", keeper.End(other, true, w, _ => true) is null, "");
        keeper.Begin(other);
        Check("another program is in front: no focus is taken", keeper.End(null, false, w, _ => true) is null, "");
        Check("an earlier operation's control is not remembered", keeper.End(null, true, w, _ => true) == w, "");

        // The window: one method disables it, and that method gives the focus back.
        string files = HandTestFaults.Source("MainWindow.Files.cs"), body = HandTestFaults.Body(files, "SetFileOperationBusy");
        int begin = body.IndexOf("_busyFocus.Begin(", StringComparison.Ordinal), off = body.IndexOf("IsEnabled = !isBusy", StringComparison.Ordinal),
            end = body.IndexOf("_busyFocus.End(", StringComparison.Ordinal), give = body.IndexOf("Keyboard.Focus(target)", StringComparison.Ordinal);
        Check("the window notes the focus before it is disabled and gives it back after it is enabled",
              begin > 0 && begin < off && off < end && end < give, $"{begin} {off} {end} {give}");
        var root = HandTestFaults.Source("MainWindow.xaml.cs").Length > 0 ? Directory.GetFiles(Root(), "MainWindow*.cs") : [];
        var places = root.SelectMany(f => Regex.Matches(File.ReadAllText(f), @"^\s*(this\.)?IsEnabled = [^,\n]*;", RegexOptions.Multiline)
            .Select(m => Path.GetFileName(f) + ": " + m.Value.Trim())).ToList();
        Check("no other code disables the window", root.Length > 30 && places.Count == 1, string.Join(" | ", places));
    }

    private static Item? Operation(bool lost, bool removed, bool fix)
    {
        Item window = new("window"), button = new("button");
        var keys = new Keyboard(window) { Focus = button };
        var keeper = new BusyFocus<Item>();
        keeper.Begin(keys.Focus);
        keys.Enable(false);
        if (lost) keys.RunQueuedCheck();
        if (removed) button.InWindow = false;
        keys.Enable(true);
        if (fix && keeper.End(keys.Focus, true, window, i => i.InWindow) is { } target) keys.Focus = target;
        keys.RunQueuedCheck();
        return keys.Focus;
    }

    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "MainWindow.xaml.cs"))) dir = dir.Parent;
        return dir?.FullName ?? ".";
    }
}
