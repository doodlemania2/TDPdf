using System.Runtime.InteropServices;
using PdfSharpCore.Drawing;
using PdfSharpCore.Fonts;
using TDPdf.Services;

// The DjVu tests start this very program as a stand-in for `TDPdf.exe --djvu-worker` (DjvuTests.cs).
if (args.Length >= 2 && args[0] == "--fake-djvu-worker") return DjvuFakeWorker.Run(args[1]);

// Pin the culture before anything creates a PdfPage. PdfSharpCore sizes a new page from the
// machine's region (A4 when metric, Letter otherwise), and the fixtures assume US Letter, so a
// metric runner (the Linux release runner) would otherwise fail ~35 geometry checks.
System.Globalization.CultureInfo.DefaultThreadCurrentCulture =
System.Globalization.CultureInfo.DefaultThreadCurrentUICulture =
System.Globalization.CultureInfo.CurrentCulture =
System.Globalization.CultureInfo.CurrentUICulture = new System.Globalization.CultureInfo("en-US");

// ── Put the platform's PDFium where the shipping code expects to find it ───────────────
// PdfiumInterop probes its capabilities with NativeLibrary.TryLoad("pdfium.dll"), which does
// NOT consult a DllImportResolver. On Windows that file sits beside the exe, so it just
// works; here the package nests it under runtimes/<rid>/native with a platform name. Copying
// it to the output as "pdfium.dll" reproduces the shipping layout instead of weakening the
// probe to suit the test.
{
    string want = Path.Combine(AppContext.BaseDirectory, "pdfium.dll");
    if (!File.Exists(want))
    {
        foreach (var c in Directory.GetFiles(AppContext.BaseDirectory, "*pdfium*", SearchOption.AllDirectories))
        {
            if (!NativeLibrary.TryLoad(c, out var probe)) continue;   // wrong architecture
            NativeLibrary.Free(probe);
            File.Copy(c, want, overwrite: true);
            Console.WriteLine($"native: {Path.GetRelativePath(AppContext.BaseDirectory, c)}");
            break;
        }
    }
}

NativeLibrary.SetDllImportResolver(typeof(PdfiumInterop).Assembly, (name, asm, path) =>
{
    if (!name.StartsWith("pdfium", StringComparison.OrdinalIgnoreCase)) return IntPtr.Zero;
    foreach (var c in Directory.GetFiles(AppContext.BaseDirectory, "*pdfium*", SearchOption.AllDirectories))
        if (NativeLibrary.TryLoad(c, out var h)) return h;
    return IntPtr.Zero;
});

GlobalFontSettings.FontResolver = new R();

int failures = 0;
void Check(string label, bool ok, string detail = "")
{
    if (!ok) failures++;
    Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {label}{(detail.Length > 0 ? "  — " + detail : "")}");
}

// One folder per run: concurrent runs (parallel worktrees, CI) used to share a fixed folder and
// read each other's half-written files.
string tmp = Path.Combine(Path.GetTempPath(), $"tdpdf-redact-test-{Environment.ProcessId}-{Guid.NewGuid():N}");
Directory.CreateDirectory(tmp);

Console.WriteLine($"pdfium edit API: {PdfiumInterop.AvailableEditApi}");
Console.WriteLine($"  page content={PdfiumInterop.CanEditPageContent} formXObjects={PdfiumInterop.CanEditFormXObjectContent}");
Console.WriteLine();

// ── Fixture ────────────────────────────────────────────────────────────────────────────
// Three separate runs, plus metadata carrying the same secret — redacting a name from the
// body while leaving it in the Title is the classic miss.
string src = Path.Combine(tmp, "src.pdf");
{
    var doc = new PdfSharpCore.Pdf.PdfDocument();
    doc.Info.Title = "SECRETPASSWORD12345 quarterly report";
    doc.Info.Author = "SECRETPASSWORD12345";
    doc.Info.Subject = "confidential";
    var page = doc.AddPage();
    using var gfx = XGraphics.FromPdfPage(page);
    var font = new XFont("Helvetica", 14);
    gfx.DrawString("SECRETPASSWORD12345", font, XBrushes.Black, 60, 100);
    gfx.DrawString("KEEPTHISVISIBLE", font, XBrushes.Black, 60, 300);
    gfx.DrawString("ALSOKEEPTHIS", font, XBrushes.Black, 60, 500);
    doc.Save(src);
}

static (string text, double height) Read(string path)
{
    using var d = UglyToad.PdfPig.PdfDocument.Open(path);
    var p = d.GetPage(1);
    return (p.Text, p.Height);
}

static string MetaOf(string path)
{
    using var d = PdfSharpCore.Pdf.IO.PdfReader.Open(path, PdfSharpCore.Pdf.IO.PdfDocumentOpenMode.InformationOnly);
    return $"{d.Info.Title}|{d.Info.Author}|{d.Info.Subject}";
}

var (beforeText, h) = Read(src);
int opsBefore = Streams.TextShowingOps(src);
Console.WriteLine("Fixture");
Check("all three runs present",
      beforeText.Contains("SECRETPASSWORD12345") && beforeText.Contains("KEEPTHISVISIBLE") && beforeText.Contains("ALSOKEEPTHIS"));
Check("metadata carries the secret too", MetaOf(src).Contains("SECRETPASSWORD12345"), MetaOf(src));
Check("three text-drawing operators in the file", opsBefore == 3, $"{opsBefore}");

// Derive the geometry from the actual glyph boxes rather than guessing at font metrics —
// a hand-picked rectangle silently became the wrong shape once already.
static (double L, double B, double R, double T) BoxOf(string path, string word)
{
    using var d = UglyToad.PdfPig.PdfDocument.Open(path);
    var w = d.GetPage(1).GetWords().First(x => x.Text.Contains(word, StringComparison.Ordinal));
    var b = w.BoundingBox;
    return (b.Left, b.Bottom, b.Right, b.Top);
}

var secret = BoxOf(src, "SECRETPASSWORD12345");
Console.WriteLine($"secret glyph box: L={secret.L:F1} B={secret.B:F1} R={secret.R:F1} T={secret.T:F1}");

// Comfortably around the whole run, and nowhere near the next one.
var band = new PdfiumInterop.PdfRect(
    Left: secret.L - 10, Bottom: secret.B - 6, Right: secret.R + 10, Top: secret.T + 6);
Console.WriteLine($"\nRedacting band y {band.Bottom:F1}..{band.Top:F1} of a {h:F0}pt page\n");

// ── 1. The happy path, through the full pipeline ───────────────────────────────────────
Console.WriteLine("Apply");
string dest = Path.Combine(tmp, "redacted.pdf");
if (File.Exists(dest)) File.Delete(dest);

var res = PdfRedaction.Apply(src, dest, new PdfRedaction.Request
{
    RectsByPage = new Dictionary<int, IReadOnlyList<PdfiumInterop.PdfRect>> { [0] = new[] { band } },
    RemovePartialOverlaps = true,
    ScrubMetadata = true,
});

Check("succeeded", res.Ok, res.Error ?? "");
Console.WriteLine($"        removed={res.ObjectsRemoved} invisible={res.InvisibleTextRemoved} partial={res.Partial.Count} survivors={res.Survivors.Count}");

if (res.Ok && File.Exists(dest))
{
    var (after, _) = Read(dest);
    Console.WriteLine($"        text after: \"{after.Replace("\n", " ")}\"");
    Check("secret gone from extracted text", !after.Contains("SECRETPASSWORD12345"));
    Check("untouched run survives (KEEPTHISVISIBLE)", after.Contains("KEEPTHISVISIBLE"));
    Check("untouched run survives (ALSOKEEPTHIS)", after.Contains("ALSOKEEPTHIS"));
    Check("metadata scrubbed", !MetaOf(dest).Contains("SECRETPASSWORD12345"), MetaOf(dest));

    // The check that separates real redaction from theatre. Counting the OPERATOR, not the
    // string: PdfSharpCore embeds a subset font and writes glyph indices, so "SECRET…" is not in
    // the content stream even before the redaction — searching for it would pass on a file where
    // the text is completely intact. Tj/TJ is plain ASCII whatever the font does, and the fixture
    // draws three runs, so exactly one of them must have disappeared.
    Check("one text-drawing operator was removed from the file, leaving two",
          opsBefore == 3 && Streams.TextShowingOps(dest) == 2,
          $"{opsBefore} before, {Streams.TextShowingOps(dest)} after");
}

// ── 2. The refusal path ────────────────────────────────────────────────────────────────
// A rectangle that covers a run's centre but only partially overlaps its object, with
// partial removal switched OFF. The object survives, so text remains inside the redacted
// area — and the pipeline must REFUSE to produce a file rather than hand back one the user
// would reasonably believe was safe.
Console.WriteLine("\nRefusal when content would survive");
string refused = Path.Combine(tmp, "should-not-exist.pdf");
if (File.Exists(refused)) File.Delete(refused);

// Straddles the run: contains its CENTRE (so verification must see a survivor) but not its
// full extent (so the object is only a partial overlap and is therefore left in place).
double cx = (secret.L + secret.R) / 2.0;
var narrow = new PdfiumInterop.PdfRect(
    Left: cx - 25, Bottom: secret.B - 4, Right: cx + 25, Top: secret.T + 4);
Console.WriteLine($"  straddling rect L={narrow.Left:F1} R={narrow.Right:F1} (run is {secret.L:F1}..{secret.R:F1})");
var res2 = PdfRedaction.Apply(src, refused, new PdfRedaction.Request
{
    RectsByPage = new Dictionary<int, IReadOnlyList<PdfiumInterop.PdfRect>> { [0] = new[] { narrow } },
    RemovePartialOverlaps = false,          // leave partially-overlapping objects in place
    ScrubMetadata = true,
});

Console.WriteLine($"        removed={res2.ObjectsRemoved} partial={res2.Partial.Count} survivors={res2.Survivors.Count}");
Check("reported not-ok", !res2.Ok, res2.Error ?? "(no error given)");
Check("named the surviving text", res2.Survivors.Count > 0,
      res2.Survivors.Count > 0 ? string.Join(",", res2.Survivors) : "none");
Check("NO output file was written", !File.Exists(refused));

Geometry.Run(Check, tmp);
PageSize.Run(Check, tmp);
OcrModels.Run(Check, tmp);
OcrModelDownloaderTests.Run(Check, tmp);
ImageGuard.Run(Check, tmp);
Raster.Run(Check, tmp, Geometry.RenderFirstPage);
Flatten.Run(Check, tmp, Geometry.RenderFirstPage);
FlattenDpi.Run(Check, tmp);
AttachmentTests.Run(Check);
FormImportTests.Run(Check);
Forms.Run(Check, tmp);
FormSiblings.Run(Check, tmp);
FieldChromeTests.Run(Check, tmp);
FontDictStyleTests.Run(Check);
FormMergeTests.Run(Check, tmp);
PageFormsTests.Run(Check, tmp);
SourceRepairTests.Run(Check, tmp);
WindowHandoverTests.Run(Check, tmp);
RepairLossTests.Run(Check, tmp);
PageLabelTests.Run(Check, tmp);
NullOutline.Run(Check);
FlattenOrphanWidgets.Run(Check, tmp);
HostileInput.Run(Check, tmp);
NameGroups.Run(Check, tmp);
FontRuns.Run(Check);
TextEdit.Run(Check, tmp);
ParagraphTests.Run(Check, tmp);
Measure.Run(Check, tmp);
PageMove.Run(Check);
PageRemap.Run(Check);
CanvasPixelsTests.Run(Check);
FileDialogTests.Run(Check);
FaultSinkTests.Run(Check);
MarkArrangeTests.Run(Check);
ContextMenuTests.Run(Check);
AnglesTests.Run(Check);
UntestedPureCodeTests.Run(Check, tmp);
ClosedTabTests.Run(Check);
SpreadRowsTests.Run(Check);
SessionStateTests.Run(Check);
SessionStateTests.Expiry(Check);
SessionStateTests.HandOver(Check);
OpenBatchTests.Run(Check);
WhatsNewTests.Run(Check);
HighlightMultiplyTests.Run(Check);
LruCacheTests.Run(Check);
CropMarginsTests.Run(Check);
AnnotationFrameTests.Run(Check);
PageRangeSpecTests.Run(Check);
ShellVerbTests.Run(Check);
CompareTests.Run(Check, tmp);
PdfUaTests.Run(Check, tmp);
EpubExportTests.Run(Check, tmp);
DateCulture.Run(Check, tmp);
ProtectedSaveId.Run(Check, tmp);
SignatureScan.Run(Check);
SignatureInspect.Run(Check, tmp);
Duplicate.Run(Check, tmp);
LetterSpacing.Run(Check);
RtlLayout.Run(Check);
RtlReadingOrderTests.Run(Check);
FieldTextLayoutTests.Run(Check);
XrefRevisions.Run(Check);
ProtectedStrings.Run(Check);
XrefStreamSize.Run(Check);
PasswordProtection.Run(Check);
SelectCursor.Run(Check);
PortableInstall.Run(Check);
SystemToolTests.Run(Check);
DllSearchPathsTests.Run(Check);
AtomicSave.Run(Check, tmp);
FilePaths.Run(Check, tmp);
OutsideChange.Run(Check, tmp);
ZoomAnchor.Run(Check);
WindowFit.Run(Check);
WindowPlacement.Run(Check);
SplitViewTests.Run(Check);
PaperSizeNamesTests.Run(Check);
InkDots.Run(Check, tmp);
RegionCopy.Run(Check, tmp);
RedactVerify.Run(Check, tmp);
RegionRasterTests.Run(Check, tmp);
MergeTests.Run(Check, tmp);
RedactAnnotations.Run(Check, tmp);
RedactResidue.Run(Check, tmp);
RedactCopies.Run(Check, tmp);
RedactHidden.Run(Check, tmp);
RedactNested.Run(Check, tmp);
SignatureMerge.Run(Check, tmp);
SignatureInkTests.Run(Check);
PrintFlags.Run(Check, tmp);
PrintDuplex.Run(Check);
PrintPlan.Run(Check);
ColorTests.Run(Check);
PrintRaster.Run(Check);
OpaquePixelsTests.Run(Check, tmp);
OcrTextFitTests.Run(Check, tmp);
TextSearch.Run(Check, tmp);
RtlSearch.Run(Check, tmp);
RedactCoverage.Run(Check, tmp);
TurnedText.Run(Check, tmp);
TurnedSelection.Run(Check, tmp);
SearchNormalise.Run(Check);
InvertedText.Run(Check, tmp);
NightModeImages.Run(Check, tmp);
Documenso.Run(Check, tmp);
DocumensoSend.Run(Check, tmp);
DocumensoLive.Run(Check);
DocumensoSendLive.Run(Check, tmp);
DocumensoRequests.Run(Check, tmp);
DocumensoRequestsLive.Run(Check);
DocumensoSelfSign.Run(Check);
DocumensoSelfSignLive.Run(Check, tmp);
DocumensoConnect.Run(Check);
DocumensoWeb.Run(Check);
SaveNormalize.Run(Check);
PureLogic.Run(Check);
LineAngleSnapTests.Run(Check);
SettingsShortcutTests.Run(Check);
PromptDefaults.Run(Check);
HandTestFaults.Run(Check);
RedactThenAdd.Run(Check, tmp);
BusyFocusTests.Run(Check);
InstallLockTests.Run(Check, tmp);
CleanupSecurity.Run(Check, tmp);
OutputGuardTests.Run(Check, tmp);
AnnotationBakeTests.Run(Check, tmp);
StampTests.Run(Check, tmp);
WatermarkTests.Run(Check, tmp);
UpdateCheckTests.Run(Check);
EpubTests.Run(Check, tmp);
// The DjVu checks start this exe as a worker (Environment.ProcessPath); the Stryker wrapper runs the harness
// inside the test host, where that path is the host, so it sets PDFCORE_SKIP_DJVU=1 (no mutated file is DjVu code).
if (Environment.GetEnvironmentVariable("PDFCORE_SKIP_DJVU") != "1") DjvuTests.Run(Check, tmp);
PictureTests.Run(Check, tmp);

Console.WriteLine();
try { Directory.Delete(tmp, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
Console.WriteLine(failures == 0 ? "ALL PASS" : $"{failures} FAILURE(S)");
return failures == 0 ? 0 : 1;

file sealed class R : IFontResolver
{
    public string DefaultFontName => "Helvetica";
    public byte[] GetFont(string faceName)
    {
        foreach (var p in new[] { "/System/Library/Fonts/Supplemental/Arial.ttf",
                                  "/Library/Fonts/Arial.ttf",
                                  "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf",
                                  "/usr/share/fonts/truetype/liberation/LiberationSans-Regular.ttf" })
            if (File.Exists(p)) return File.ReadAllBytes(p);
        throw new FileNotFoundException("no usable system font");
    }
    public FontResolverInfo ResolveTypeface(string f, bool b, bool i) => new("Helvetica");
}
