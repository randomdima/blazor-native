using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.Loader;
using BlazorNative.Components;
using BlazorNative.Dom;

namespace BlazorNative.Tests;

/// <summary>
/// The engine's diagnostics (<see cref="PerformanceDiagnostics"/>): on for this assembly by its runtimeconfig, for the tests
/// that assert figures. Off is checked in a load context of its own, whose copy of the engine reads the switch while it is
/// off: the setting is read once per process, a <c>static readonly</c> the JIT folds.
/// </summary>
[Collection(TextPorts.Collection)]
public class PerformanceDiagnosticsTests
{
    private static readonly string[] Off = ["the switch read off"];

    [Fact]
    public void TheTestsTurnThemOnByConfiguration() => Assert.True(PerformanceDiagnostics.Enabled);

    [Fact]
    public void OnAnUpdateAndAnEventAreMeasured()
    {
        long[] figures = Checks.Measure();
        string names = string.Join(", ", Checks.Names.Zip(figures, (n, f) => $"{n} {f}"));
        Assert.True(figures.Where((f, i) => !Checks.MayBeZero.Contains(Checks.Names[i])).All(f => f > 0), names);
    }

    [Fact]
    public void OffNothingIsMeasuredThoughTheUpdateRuns()
    {
        long[] figures = (long[])RunOff(nameof(Checks.Measure));
        Assert.True(figures.All(f => f == 0), string.Join(", ", Checks.Names.Zip(figures, (n, f) => $"{n} {f}")));
    }

    [Fact]
    public void OffUiDemosTestsTabShowsTheNoteAndCollectsNothing() => RunOff(nameof(Checks.TestsTabWithout));

    [Fact]
    public void OnUiDemosTestsTabShowsTheFigures() => Checks.TestsTabWith();

    [Fact]
    public void TurningThemOnAfterTheEngineReadThemOffFails() => RunOff(nameof(Checks.EnableAfterTheRead));

    /// <summary>
    /// uidemo's native startup turns them on first, before anything can read the setting (a later Enable() would throw): its
    /// <c>CreateBuilder</c> (Program.Native.cs), which Program.cs calls first.
    /// </summary>
    [Fact]
    public void UiDemoTurnsThemOnFirst()
    {
        MethodInfo main = typeof(UiDemo.DemoRoot).Assembly.EntryPoint!.DeclaringType!.GetMethod("CreateBuilder", BindingFlags.NonPublic | BindingFlags.Static)!;
        byte[] il = main.GetMethodBody()!.GetILAsByteArray()!;
        const byte Nop = 0x00, Call = 0x28;
        int first = Array.FindIndex(il, b => b != Nop);
        Assert.Equal(Call, il[first]);
        Assert.Equal(typeof(PerformanceDiagnostics).GetMethod(nameof(PerformanceDiagnostics.Enable)), main.Module.ResolveMethod(BitConverter.ToInt32(il, first + 1)));
    }

    // ---- diagnostics off, in a load context of their own ----

    private static readonly Lock s_gate = new();
    private static Type s_offChecks;

    /// <summary>Runs a static method of <see cref="Checks"/> in the copy whose engine read the switch off; what it returns.</summary>
    private static object RunOff(string check)
    {
        lock (s_gate)
        {
            s_offChecks ??= LoadOff();
            try
            {
                return s_offChecks.GetMethod(check)!.Invoke(null, null);
            }
            catch (TargetInvocationException e)
            {
                ExceptionDispatchInfo.Capture(e.InnerException!).Throw();
                throw;
            }
        }
    }

    private static Type LoadOff()
    {
        Assert.True(PerformanceDiagnostics.Enabled);            // read here before the switch moves: this copy stays on
        var context = new OffContext(Path.GetDirectoryName(typeof(PerformanceDiagnosticsTests).Assembly.Location)!);
        Type checks = context.LoadFromAssemblyName(typeof(Checks).Assembly.GetName()).GetType(typeof(Checks).FullName!)!;
        AppContext.SetSwitch(PerformanceDiagnostics.SwitchName, false);
        try
        {
            Assert.Equal(Off, (string[])checks.GetMethod(nameof(Checks.ReadSetting))!.Invoke(null, null)!);
        }
        finally
        {
            AppContext.SetSwitch(PerformanceDiagnostics.SwitchName, true);
        }
        return checks;
    }

    /// <summary>This repository's assemblies loaded anew, so their statics are their own; the framework's and packages' shared.</summary>
    private sealed class OffContext(string directory) : AssemblyLoadContext("diagnostics off")
    {
        protected override Assembly Load(AssemblyName name)
        {
            string path = Path.Combine(directory, name.Name + ".dll");
            bool ours = name.Name!.StartsWith("BlazorNative", StringComparison.Ordinal) || name.Name is "uidemo" or "razortasks" or "razorsettings";
            return ours && File.Exists(path) ? LoadFromAssemblyPath(path) : null;
        }
    }

    /// <summary>What runs in both copies; public and static for reflection, returning only the framework's types.</summary>
    public static class Checks
    {
        public static readonly string[] Names =
        [
            "StyleBytes", "LayoutBytes", "PaintBytes", "ElementsRestyled", "LastChange", "Counters.Boxes", "Counters.Layouts",
            "Counters.BuildBytes", "ElementsChanged", "RestyledBytes", "BoxesClassified", "LastEventEdits", "LastEventComponentsRendered", "LastEventAllocated",
            "Phases.Matching", "Phases.Values", "Totals.Events", "Totals.ApplyMilliseconds",
        ];

        /// <summary>Layout and paint allocate nothing once warm (Performance-Plan.md P4, P5): 0 even when measured.</summary>
        public static readonly string[] MayBeZero = ["LayoutBytes", "PaintBytes", "Counters.BuildBytes"];

        public static string[] ReadSetting() => PerformanceDiagnostics.Enabled ? ["the switch read on"] : Off;

        /// <summary>
        /// A layout change with a transition starting (the animator runs) and a Razor event in UiDemo: each figure of
        /// <see cref="Names"/>, after asserting that the work they measure ran.
        /// </summary>
        public static long[] Measure()
        {
            (Document document, DocumentView view) = MarkupPage.Load("""
                <!DOCTYPE html><html><head><style>
                div { width: 100px; height: 20px; background: #ffffff; transition: background-color 1s; }
                .on { width: 120px; background: #000000; }
                </style></head><body><div id="a">text</div></body></html>
                """);
            Tree.ById(document, "a").SetAttribute(document.Atoms.Intern("class"), "on");
            int styled = view.Style.ElementsStyled;
            Assert.Equal(ViewChange.LaidOut, view.Update(400, 300));
            Assert.True(view.Style.ElementsStyled > styled);
            Assert.True(view.Animations.NeedsFrames);
            Assert.NotEmpty(view.List.Commands);
            Assert.True(view.StyleMilliseconds > 0 && view.LayoutMilliseconds > 0 && view.PaintMilliseconds > 0);     // always kept

            using var demo = new Demo();
            demo.Click(demo.Id("tab-tests"));
            Assert.NotNull(demo.Document.GetElementById("page-tests"));
            DomRenderer razor = demo.Razor;
            return
            [
                view.StyleBytes, view.LayoutBytes, view.PaintBytes, view.ElementsRestyled, (long)view.LastChange, view.Layout.Counters.Boxes,
                view.Layout.Counters.Layouts, view.Layout.Counters.BuildBytes, view.Style.ElementsChanged, view.Style.RestyledBytes, view.BoxesClassified,
                razor.LastEventEdits, razor.LastEventComponentsRendered, razor.LastEventAllocated,
                view.Style.Phases.Matching.Ticks, view.Style.Phases.Values.Ticks, razor.Totals.Events, (long)Math.Ceiling(razor.Totals.ApplyMilliseconds),
            ];
        }

        public static void TestsTabWithout()
        {
            using var demo = new Demo();
            demo.Click(demo.Id("tab-tests"));
            demo.Click(demo.Id("scenario-restyle"));
            demo.Frame();
            demo.Frame();
            Assert.NotNull(demo.Document.GetElementById("test-restyle"));
            Assert.Contains(PerformanceDiagnostics.SwitchName, demo.Text("cost-off"));
            Assert.Contains(PerformanceDiagnostics.EnvironmentVariable + "=1", demo.Text("cost-off"));
            Assert.Null(demo.Document.GetElementById("cost-change"));
            Assert.Equal(default, demo.Razor.Window.LastUpdate);
            Assert.Equal(default, demo.Razor.Window.LastEvent);
            Assert.False(demo.Razor.Window.FrameRequested);                 // no figures to wait a frame for
        }

        public static void TestsTabWith()
        {
            using var demo = new Demo();
            demo.Click(demo.Id("tab-tests"));
            demo.Click(demo.Id("scenario-restyle"));
            demo.Frame();
            Assert.Null(demo.Document.GetElementById("cost-off"));
            Assert.Equal("opened Restyle reach", demo.Text("cost-change"));
            Assert.Contains("restyled", demo.Text("cost-restyled"));
            Assert.NotEqual(default, demo.Razor.Window.LastEvent);
        }

        public static void EnableAfterTheRead() => Assert.Throws<InvalidOperationException>(PerformanceDiagnostics.Enable);
    }
}
