using TDPdf.Services;

/// <summary>
/// Pins the two pure decisions behind the update notice: when a check is due, and whether the EXE on
/// disk is newer than the running build (which is what makes the status bar say a restart is waiting).
/// </summary>
internal static class UpdateCheckTests
{
    public static void Run(Action<string, bool, string> Check)
    {
        Console.WriteLine();
        Console.WriteLine("── update check decisions ─────────────────────────────────────");

        var now = new DateTime(2026, 11, 26, 12, 0, 0, DateTimeKind.Utc);
        var twelve = TimeSpan.FromHours(12);
        string Stamp(TimeSpan ago) => (now - ago).ToString("O");

        Check("interval: no stamp stored means a check is due", UpdateCheckPolicy.IntervalElapsed(null, now, twelve), "");
        Check("interval: an unparseable stamp means a check is due", UpdateCheckPolicy.IntervalElapsed("not a date", now, twelve), "");
        Check("interval: an empty stamp means a check is due", UpdateCheckPolicy.IntervalElapsed("", now, twelve), "");
        Check("interval: a check a minute ago is not due", !UpdateCheckPolicy.IntervalElapsed(Stamp(TimeSpan.FromMinutes(1)), now, twelve), "");
        Check("interval: eleven hours fifty-nine minutes ago is not due",
              !UpdateCheckPolicy.IntervalElapsed(Stamp(twelve - TimeSpan.FromMinutes(1)), now, twelve), "");
        Check("interval: exactly twelve hours ago is due (the boundary counts)",
              UpdateCheckPolicy.IntervalElapsed(Stamp(twelve), now, twelve), "");
        Check("interval: three days ago is due", UpdateCheckPolicy.IntervalElapsed(Stamp(TimeSpan.FromDays(3)), now, twelve), "");
        Check("interval: a stamp in the future (clock moved back) is due rather than disabling checks",
              UpdateCheckPolicy.IntervalElapsed(now.AddHours(5).ToString("O"), now, twelve), "");
        Check("interval: a zero interval is always due once a stamp exists",
              UpdateCheckPolicy.IntervalElapsed(Stamp(TimeSpan.Zero), now, TimeSpan.Zero), "");

        var running = new Version(2, 3, 0, 0);
        Check("restart pending: a newer file version is pending", UpdateCheckPolicy.IsNewerThanRunning("2.3.1.0", running), "");
        Check("restart pending: a newer minor version is pending", UpdateCheckPolicy.IsNewerThanRunning("2.4.0.0", running), "");
        Check("restart pending: the same version is not", !UpdateCheckPolicy.IsNewerThanRunning("2.3.0.0", running), "");
        Check("restart pending: an older file version is not", !UpdateCheckPolicy.IsNewerThanRunning("2.2.9.9", running), "");
        Check("restart pending: a missing file version is not", !UpdateCheckPolicy.IsNewerThanRunning(null, running), "");
        Check("restart pending: an unparseable file version is not", !UpdateCheckPolicy.IsNewerThanRunning("garbage", running), "");
        Check("restart pending: a three-part file version is read as such (2.3.1 > 2.3.0.0)",
              UpdateCheckPolicy.IsNewerThanRunning("2.3.1", running), "");

        // tdpdf.com/version.json is input from the network: only a plain four-part version counts.
        static Version? Parse(string json) => UpdateCheckPolicy.ParseLatestVersion(System.Text.Encoding.UTF8.GetBytes(json));
        const string hash = "0000000000000000000000000000000000000000000000000000000000000000";
        string published = "{\"version\":\"3.1.0.0\",\"tag\":\"v3.1.0.0\",\"url\":\"https://tdpdf.com/download/\",\"sha256\":\"" + hash + "\"}";

        Check("version.json: the published shape gives its version", Parse(published) == new Version(3, 1, 0, 0), "");
        Check("version.json: only \"version\" is needed", Parse("{\"version\":\"3.1.0.0\"}") == new Version(3, 1, 0, 0), "");
        Check("version.json: a byte order mark is accepted", Parse("\uFEFF{\"version\":\"3.1.0.0\"}") == new Version(3, 1, 0, 0), "");
        Check("version.json: the largest file version is accepted",
              Parse("{\"version\":\"65535.65535.65535.65535\"}") == new Version(65535, 65535, 65535, 65535), "");

        foreach (var (why, body) in new (string, string)[]
        {
            ("an empty body", ""),
            ("an HTML error page", "<!DOCTYPE html><html><body>503</body></html>"),
            ("truncated JSON", "{\"version\":\"3.1"),
            ("an array", "[\"3.1.0.0\"]"),
            ("a bare string", "\"3.1.0.0\""),
            ("null", "null"),
            ("a missing field", "{\"tag\":\"v3.1.0.0\"}"),
            ("a number", "{\"version\":3.1}"),
            ("an object", "{\"version\":{\"major\":3}}"),
            ("a null field", "{\"version\":null}"),
            ("a v prefix", "{\"version\":\"v3.1.0.0\"}"),
            ("two parts", "{\"version\":\"3.1\"}"),
            ("five parts", "{\"version\":\"3.1.0.0.0\"}"),
            ("spaces", "{\"version\":\" 3.1.0.0 \"}"),
            ("a trailing newline", "{\"version\":\"3.1.0.0\\n\"}"),
            ("a sign", "{\"version\":\"+3.1.0.0\"}"),
            ("other digits", "{\"version\":\"\u0663.1.0.0\"}"),
            ("a part above 65535", "{\"version\":\"65536.0.0.0\"}"),
            ("an absurd part", "{\"version\":\"999999999999999999999.0.0.0\"}"),
            ("an unpaired surrogate", "{\"version\":\"\\uD800\"}"),
            ("deep nesting", new string('[', 5000)),
        })
        {
            Check($"version.json: {why} gives no version", Parse(body) is null, "");
        }
        Check("version.json: invalid UTF-8 gives no version",
              UpdateCheckPolicy.ParseLatestVersion(new byte[] { (byte)'{', 0xFF, 0xFE, (byte)'}' }) is null, "");
        Check("version.json: no body gives no version", UpdateCheckPolicy.ParseLatestVersion(null) is null, "");

        static byte[]? Read(int length) =>
            UpdateCheckPolicy.ReadCappedAsync(new MemoryStream(new byte[length])).GetAwaiter().GetResult();
        Check("response cap: a small body is read whole", Read(200)?.Length == 200, "");
        Check("response cap: exactly the cap is read", Read(UpdateCheckPolicy.MaxResponseBytes)?.Length == UpdateCheckPolicy.MaxResponseBytes, "");
        Check("response cap: one byte more is refused", Read(UpdateCheckPolicy.MaxResponseBytes + 1) is null, "");
        Check("response cap: a very large body is refused", Read(20_000_000) is null, "");
    }
}
