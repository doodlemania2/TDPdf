using TDPdf.Services;

internal static class SessionStateTests
{
    public static void Run(Action<string, bool, string> Check)
    {
        string root = Path.Combine(Path.GetTempPath(), "tdpdf-tabs-" + Guid.NewGuid().ToString("N"));
        string P(string n) => Path.Combine(root, n);
        TabViewState S(string n, int page = 0, double zoom = 0, string fit = "None", string mode = "Single") =>
            new(P(n), page, zoom, fit, mode);

        // ── session view state JSON ──────────────────────────────────────────────────────────
        var states = new List<TabViewState> { S("one.pdf", 4, 1.5, "None", "Continuous"), S("two.pdf", 0, 0, "Width", "Single") };
        string json = SessionState.Serialize(states);
        var back = SessionState.Parse(json);
        Check("session: JSON round-trips", back.Count == 2 && back[0] == states[0] && back[1] == states[1], json);

        // #246: every tab keeps its own view, including the two-page strip, through save, merge and reopen.
        var perTab = new List<TabViewState>
        {
            S("a.pdf", 1, 0, "Width", "TwoPageContinuous"), S("b.pdf", 2, 0, "None", "Grid"), S("c.pdf", 3, 1.25, "None", "Continuous"),
        };
        var perTabBack = SessionState.Parse(SessionState.Serialize(perTab));
        Check("session: each tab keeps its own view mode", perTabBack.Count == 3
              && perTabBack[0].ViewMode == "TwoPageContinuous" && perTabBack[1].ViewMode == "Grid" && perTabBack[2].ViewMode == "Continuous",
              string.Join(",", perTabBack.Select(t => t.ViewMode)));
        string perTabMerged = SessionState.Merge(SessionState.Serialize(perTab), new[] { P("a.pdf"), P("b.pdf"), P("c.pdf") },
            new[] { S("b.pdf", 9, 0, "None", "Single") });
        var mergedModes = SessionState.Parse(perTabMerged).ToDictionary(t => Path.GetFileName(t.Path), t => t.ViewMode);
        Check("session: a window saving one tab leaves the others' views alone",
              mergedModes["a.pdf"] == "TwoPageContinuous" && mergedModes["b.pdf"] == "Single" && mergedModes["c.pdf"] == "Continuous",
              string.Join(",", mergedModes.Select(kv => kv.Key + "=" + kv.Value)));
        Check("session: a tab with no saved state has no view to apply", SessionState.For(perTabBack, P("none.pdf")).ViewMode == "", "");
        Check("session: empty serialises to empty", SessionState.Serialize(new List<TabViewState>()) == "", "");
        Check("session: garbage parses to empty", SessionState.Parse("{not json").Count == 0 && SessionState.Parse(null).Count == 0 && SessionState.Parse("[null]").Count == 0, "");
        var hostile = SessionState.Parse("[{\"Path\":\"" + P("x.pdf").Replace("\\", "\\\\") + "\",\"Page\":-7,\"Zoom\":-2,\"Fit\":null,\"ViewMode\":null}]");
        Check("session: negative page/zoom and nulls are clamped", hostile.Count == 1 && hostile[0].Page == 0 && hostile[0].Zoom == 0 && hostile[0].Fit == "None", "");
        Check("session: no password or content field exists",
              typeof(TabViewState).GetProperties().All(p => !p.Name.Contains("Password", StringComparison.OrdinalIgnoreCase)), "");

        // merge: this window replaces its own entries and leaves other windows' alone
        string saved = SessionState.Serialize(new[] { S("other.pdf", 9), S("one.pdf", 1) });
        string merged = SessionState.Merge(saved, new[] { P("other.pdf"), P("one.pdf"), P("two.pdf") },
                                           new[] { S("one.pdf", 4), S("two.pdf", 2) });
        var mp = SessionState.Parse(merged);
        Check("session: merge keeps other windows' state", mp.Any(s => s.Path == P("other.pdf") && s.Page == 9), merged);
        Check("session: merge prefers this window's state", mp.Any(s => s.Path == P("one.pdf") && s.Page == 4) && mp.Count == 3, merged);
        string pruned = SessionState.Merge(saved, new[] { P("one.pdf") }, Array.Empty<TabViewState>());
        Check("session: merge drops state for files no longer in the session", SessionState.Parse(pruned).Count == 1, pruned);

        Check("session: lookup finds the file", SessionState.For(states, P("ONE.pdf")).Page == 4 || OperatingSystem.IsLinux(), "");
        Check("session: lookup falls back to a plain open", SessionState.For(states, P("zzz.pdf")) is { Page: 0, Zoom: 0, Fit: "None" }, "");

        // ── restore filtering ────────────────────────────────────────────────────────────────
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(P("real.pdf"), "x");
            string tmp = Path.Combine(root, "tmp");
            Directory.CreateDirectory(tmp);
            File.WriteAllText(Path.Combine(tmp, "work.pdf"), "x");
            var (present, missing, offline) = SessionState.Triage(
                new[] { P("real.pdf"), P("gone.pdf"), Path.Combine(tmp, "work.pdf"), P("real.pdf"), null, "" },
                File.Exists, new SessionRoots(SessionRoots.AskSystem), tmp);
            Check("restore: existing files are kept in order", present.Count == 1 && present[0] == P("real.pdf"), string.Join(",", present));
            Check("restore: vanished files are reported", missing.Count == 1 && missing[0] == P("gone.pdf"), string.Join(",", missing));
            Check("restore: temp working copies are never reopened", !present.Concat(missing).Concat(offline).Any(x => x.StartsWith(tmp)), "");
            Check("restore: a file missing from a drive that answers has gone, not unreachable", offline.Count == 0, string.Join(",", offline));

            // Two drives: "off" does not answer, "on" does.
            string[] twoDrives = { P("on-1.pdf"), P("off-1.pdf"), P("on-gone.pdf"), P("off-2.pdf"), P("off-3.pdf") };
            string? Root(string p) => Path.GetFileName(p).StartsWith("off") ? "off" : "on";
            int deadAsked = 0;
            var filesAsked = new List<string>();
            var roots = new SessionRoots(r => { if (r == "off") deadAsked++; return r == "on"; }, Root);
            bool Exists(string p) { filesAsked.Add(Path.GetFileName(p)); return p == P("on-1.pdf"); }
            (present, missing, offline) = SessionState.Triage(twoDrives, Exists, roots, tmp);
            Check("restore: files on a drive that does not answer are kept, not counted as gone",
                  offline.SequenceEqual(new[] { P("off-1.pdf"), P("off-2.pdf"), P("off-3.pdf") })
                  && missing.SequenceEqual(new[] { P("on-gone.pdf") }) && present.SequenceEqual(new[] { P("on-1.pdf") }),
                  string.Join(",", offline) + " | " + string.Join(",", missing));
            Check("restore: a dead drive costs one wait, and none of its files is looked for, not even the first",
                  deadAsked == 1 && filesAsked.All(f => f.StartsWith("on")), $"{deadAsked} waits, files {string.Join(",", filesAsked)}");
            // The rest of the launch: the restore bar looks again, and the restore loop asks before and after an open.
            SessionState.Triage(twoDrives, Exists, roots, tmp);
            bool inLoop = roots.Answers(P("off-1.pdf")) || roots.Answers(P("off-2.pdf")) || !roots.Answers(P("on-1.pdf"));
            Check("restore: a dead drive is asked once in the whole launch", deadAsked == 1 && !inLoop, $"{deadAsked} waits");

            // The connection goes while the files are being looked up, or during the restore.
            int asked = 0;
            var dying = new SessionRoots(_ => ++asked == 1, _ => "net");
            (_, missing, offline) = SessionState.Triage(new[] { P("x.pdf"), P("y.pdf") }, _ => false, dying, tmp);
            Check("restore: a drive that goes away during the look-up does not lose its files",
                  missing.Count == 0 && offline.Count == 2 && asked == 2, $"{missing.Count} gone, {asked} asked");
            (_, missing, offline) = SessionState.Triage(twoDrives, _ => false, new SessionRoots(_ => throw new IOException("network"), Root), tmp);
            Check("restore: a drive that fails to answer counts as unreachable", missing.Count == 0 && offline.Count == 5, "");

            // Closing in the middle of a restore: A is back, B is loading, C has not started; D is another window's.
            string[] last = { P("d.pdf"), P("a.pdf"), P("b.pdf"), P("c.pdf") };
            string[] claimed = { P("a.pdf"), P("b.pdf"), P("c.pdf") };
            var (files, own, active) = SessionState.Combine(last, P("c.pdf"), claimed,
                open: new[] { P("a.pdf"), P("b.pdf") }, owed: new[] { P("b.pdf"), P("c.pdf") }, mine: P("b.pdf"), restoring: true);
            Check("session: closing half-way through a restore keeps the tabs still to come, and other windows' files",
                  files.SequenceEqual(last) && own.SequenceEqual(claimed), string.Join(",", files.Select(Path.GetFileName)));
            Check("session: and the tab that was in front last time stays the one to select", active == P("c.pdf"), active);

            // Nothing reachable, nothing opened: the list survives the close.
            (files, own, active) = SessionState.Combine(claimed, P("a.pdf"), claimed, Array.Empty<string>(), claimed, null, restoring: false);
            Check("session: an unreachable session survives a close with nothing open",
                  files.SequenceEqual(claimed) && active == P("a.pdf"), string.Join(",", files.Select(Path.GetFileName)));

            // Restored or dismissed: only what is open is kept, and the tab in front is the user's choice.
            (files, own, active) = SessionState.Combine(last, P("c.pdf"), claimed,
                new[] { P("a.pdf"), P("n.pdf") }, Array.Empty<string>(), P("n.pdf"), restoring: false);
            Check("session: once nothing is owed, a closed tab is forgotten and the active tab is this window's",
                  files.SequenceEqual(new[] { P("d.pdf"), P("a.pdf"), P("n.pdf") }) && active == P("n.pdf"), string.Join(",", files.Select(Path.GetFileName)));
            (files, own, active) = SessionState.Combine(last, P("c.pdf"), claimed, Array.Empty<string>(), Array.Empty<string>(), null, restoring: false);
            Check("session: an active file that is no longer in the list is not kept", files.SequenceEqual(new[] { P("d.pdf") }) && active == "", active);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    /// <summary>A drive or server that never comes back stops costing a wait and a notice at every launch.</summary>
    public static void Expiry(Action<string, bool, string> Check)
    {
        static string RootOf(string p) => p[..p.IndexOf('/')];
        string[] dead = { "srv/a.pdf", "srv/b.pdf" };

        var day = new DateOnly(2026, 12, 29);   // the days counted run over the end of a year

        // One launch a day, with what the last one stored. The first has nothing: a session from an older version.
        string stored = "";
        int days = 0;
        List<string> kept, dropped;
        do
        {
            (kept, dropped, stored) = SessionState.CountMisses(stored, dead, RootOf, day.AddDays(days));
            days++;
        } while (dropped.Count == 0 && days < 50);
        Check("expiry: files on a drive that never answers are dropped on the fifth day",
              days == 5 && kept.Count == 0 && dropped.SequenceEqual(dead) && stored == "", $"{days} days");

        stored = "";
        int lost = 0;
        for (int launch = 0; launch < 20; launch++)
        {
            (_, dropped, stored) = SessionState.CountMisses(stored, dead, RootOf, day);
            lost += dropped.Count;
        }
        Check("expiry: twenty launches on one day away count once", lost == 0 && stored == "20261229 srv", $"{lost} dropped, {stored}");

        (kept, dropped, stored) = SessionState.CountMisses(null, dead, RootOf, day);
        Check("expiry: a session saved by an older version, without a count, loads and counts from one",
              kept.SequenceEqual(dead) && dropped.Count == 0 && stored == "20261229 srv", stored);
        (kept, _, stored) = SessionState.CountMisses("x|-3 srv|4 srv|20261399 srv|srv| 20261201 srv|20261201,20261202,20261203,20261204,20261205 srv", dead, RootOf, day);
        Check("expiry: a damaged count is ignored and drops nothing", kept.Count == 2 && stored == "20261229 srv", stored);

        const string almost = "20261220,20261222,20261223,20261228 srv";
        var other = SessionState.CountMisses(almost, new[] { "usb/c.pdf" }, RootOf, day);
        Check("expiry: a drive that answered in between starts again from nothing", other.Misses == "20261229 usb" && other.Kept.Count == 1, other.Misses);
        var both = SessionState.CountMisses(almost, new[] { "SRV/a.pdf", "usb/c.pdf" }, RootOf, day);
        Check("expiry: each drive has its own count", both.Dropped.SequenceEqual(new[] { "SRV/a.pdf" }) && both.Kept.SequenceEqual(new[] { "usb/c.pdf" })
              && both.Misses == "20261229 usb", both.Misses);

        // A clock set back, by a little, by years, and to and fro.
        var back = SessionState.CountMisses(almost, dead, RootOf, new DateOnly(2026, 12, 22));
        Check("expiry: a clock set back drops nothing", back.Dropped.Count == 0 && back.Misses == "20261220,20261222 srv", back.Misses);
        back = SessionState.CountMisses(almost, dead, RootOf, DateOnly.MinValue);
        Check("expiry: not even one set to the first day there is", back.Dropped.Count == 0 && back.Misses == "00010101 srv", back.Misses);
        stored = "";
        lost = 0;
        for (int launch = 0; launch < 20; launch++)
        {
            (_, dropped, stored) = SessionState.CountMisses(stored, dead, RootOf, day.AddDays(launch % 2));
            lost += dropped.Count;
        }
        Check("expiry: a clock that goes to and fro does not add up", lost == 0, stored);
        (_, dropped, stored) = SessionState.CountMisses("20990101 srv", dead, RootOf, day);
        Check("expiry: a day noted by a clock that was ahead does not stop the count", dropped.Count == 0 && stored == "20261229 srv", stored);

        Check("expiry: closing with the drive still away keeps the count", SessionState.KeepMisses(almost, dead, new[] { "usb/c.pdf" }, RootOf) == almost, "");
        Check("expiry: opening a file from the drive clears it", SessionState.KeepMisses(almost, dead, new[] { "srv/new.pdf" }, RootOf) == "", "");
        Check("expiry: and so does a session with nothing left on it", SessionState.KeepMisses(almost, new[] { "usb/c.pdf" }, Array.Empty<string>(), RootOf) == "", "");
    }

    /// <summary>Files handed over by another launch, against a session restore.</summary>
    public static void HandOver(Action<string, bool, string> Check)
    {
        var opening = new List<(string? Path, TaskCompletionSource Done)>();
        var queue = new ForwardedOpenQueue((path, _) =>
        {
            var done = new TaskCompletionSource();
            opening.Add((path, done));
            return done.Task;
        });
        string Opened() => string.Join(",", opening.Select(o => o.Path));

        queue.Add("early", null);
        Check("hand-over: a file waits for the start-up file", opening.Count == 0 && queue.Count == 1, Opened());
        queue.Start();
        queue.Add("second", null);
        Check("hand-over: then files open one at a time", Opened() == "early", Opened());

        // The restore starts while "early" is still opening.
        var held = queue.HoldAsync();
        Check("hand-over: a restore waits for the file being opened", !held.IsCompleted, "");
        opening[0].Done.SetResult();
        Check("hand-over: and is then alone", held.IsCompleted && Opened() == "early", Opened());
        queue.Add("third", null);
        Check("hand-over: a file that arrives during the restore does not cancel it", Opened() == "early" && queue.Count == 2, Opened());
        queue.Resume();
        opening[1].Done.SetResult();
        opening[2].Done.SetResult();
        Check("hand-over: they open in order when the restore is done", Opened() == "early,second,third" && queue.Count == 0, Opened());
        Check("hand-over: with nothing opening, a restore starts at once", queue.HoldAsync().IsCompleted, "");
        queue.Resume();

        // The window itself cannot run here, so the order in which it does this is read from its source.
        string? main = PromptDefaults.FindRepoFile("MainWindow.xaml.cs");
        string source = main is null ? "" : File.ReadAllText(main);
        int flush = source.IndexOf("FlushPendingExternalOpen();", StringComparison.Ordinal);
        int offer = source.IndexOf("await OfferSessionRestoreAsync();", StringComparison.Ordinal);
        int hold = source.IndexOf("await Forwarded.HoldAsync();", StringComparison.Ordinal);
        int firstOpen = hold < 0 ? -1 : source.IndexOf("await OpenInTabAsync(f);", hold, StringComparison.Ordinal);
        Check("hand-over: start-up lets files through before it looks for the session's files", flush > 0 && offer > flush, $"{flush}, {offer}");
        Check("hand-over: the restore holds them before it opens anything", hold > 0 && firstOpen > hold, $"{hold}, {firstOpen}");
    }
}
