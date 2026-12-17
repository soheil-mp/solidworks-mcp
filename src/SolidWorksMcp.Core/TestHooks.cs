using SolidWorks.Interop.swconst;
using SolidWorksMcp.Core.Com;
using SolidWorksMcp.Core.Prefs;

namespace SolidWorksMcp.Core;

/// <summary>
/// Raw-API helpers for the live tests (which can't use COM types: they are embedded in this assembly only).
/// Internal; visible to SolidWorksMcp.LiveTests.
/// </summary>
internal static class TestHooks
{
    /// <summary>The allow-listed system preferences, read directly.</summary>
    public static Task<Dictionary<string, string>> PreferencesAsync(SwSession s) =>
        s.RunAsync("test_prefs", ctx =>
            SystemPrefIds.All.ToDictionary(p => $"{p.Kind}{p.Pref}", p => PreferenceScope.Read(ctx.App, p.Kind, p.Pref)));

    /// <summary>Creates a part through the raw API, bypassing the registry, so the session treats it as the user's.</summary>
    public static Task<string> NewForeignPartAsync(SwSession s) =>
        s.RunAsync("test_foreign_part", ctx =>
        {
            string tpl = ctx.App.GetUserPreferenceStringValue((int)swUserPreferenceStringValue_e.swDefaultTemplatePart);
            var d = (object?)ctx.App.NewDocument(tpl, 0, 0, 0) as SolidWorks.Interop.sldworks.IModelDoc2
                    ?? throw new SwException(ErrorCodes.FeatureFailed, "NewDocument failed.");
            return ctx.Title(d);
        });

    /// <summary>Closes a document by title through the raw API (test cleanup only).</summary>
    public static Task CloseRawAsync(SwSession s, string title) =>
        s.RunAsync("test_close_raw", ctx =>
        {
            ctx.App.CloseDoc(title);
            return 0;
        });

    /// <summary>
    /// Sets a length dimension (mm) and rebuilds, without dimension_set's checks: a broken model on purpose. Returns
    /// SetSystemValue3's status (swSetValueReturnStatus_e) and the value read back (mm).
    /// </summary>
    public static Task<(int Status, double Mm)> SetDimensionRawAsync(SwSession s, string doc, string name, double mm) =>
        s.RunAsync("test_set_dimension_raw", ctx =>
        {
            var dim = (object?)ctx.Doc.Parameter(name) as SolidWorks.Interop.sldworks.IDimension
                      ?? throw new SwException(ErrorCodes.EntityNotFound, $"No dimension '{name}'.");
            int status = dim.SetSystemValue3(mm / 1000, (int)swSetValueInConfiguration_e.swSetValue_InThisConfiguration, ComArgs.Empty);
            using (var prefs = ctx.SystemPrefs())
            {
                prefs.Toggle(SystemPrefIds.ShowErrorsEveryRebuild, false);
                ctx.Doc.EditRebuild3();
            }
            return (status, dim.SystemValue * 1000);
        }, RunOptions.Write(doc));

    /// <summary>ISldWorks.CommandInProgress as it stands between calls: read on the dispatcher, outside RunAsync, which sets it.</summary>
    public static Task<bool> CommandInProgressAsync(SwSession s) =>
        s.Dispatcher.InvokeAsync("test_cip", _ => s.Attach(launch: false).CommandInProgress, TimeSpan.FromSeconds(30));

    /// <summary>
    /// ISldWorks.CommandInProgress as a call's own work sees it: at its start, inside a call nested in it, and after that one
    /// returned. With <paramref name="fail"/> the call then throws INVALID_ARGUMENT.
    /// </summary>
    public static Task<bool[]> CommandInProgressInCallAsync(SwSession s, bool fail = false) =>
        s.RunAsync("test_cip_call", ctx =>
        {
            bool start = ctx.App.CommandInProgress;
            bool nested = s.RunAsync("test_cip_nested", inner => inner.App.CommandInProgress).GetAwaiter().GetResult();
            if (fail) throw SwException.InvalidArgument("The test's own failure.", "None.");
            return new[] { start, nested, ctx.App.CommandInProgress };
        });

    /// <summary>The document titles and paths an empty read call reads over COM: what every call pays before its own work.</summary>
    public static async Task<long> EmptyCallReadsAsync(SwSession s, string doc)
    {
        long before = Documents.DocumentRegistry.DocReads;
        await s.RunAsync("test_empty", _ => 0, RunOptions.Read(doc));
        return Documents.DocumentRegistry.DocReads - before;
    }

    /// <summary>Registers every open document as this session's own, so that its registry file holds them all.</summary>
    public static Task<int> OwnAllAsync(SwSession s) =>
        s.RunAsync("test_own_all", ctx =>
        {
            var open = ctx.App.Documents();
            foreach (var d in open) ctx.Documents.SetClass(d, Documents.DocClass.Owned, "test");
            return open.Count;
        });

    /// <summary>The document titles and paths a session's first connection reads over COM, the saved registry's re-claim included.</summary>
    public static async Task<long> ConnectReadsAsync(SwSession s)
    {
        long before = Documents.DocumentRegistry.DocReads;
        await s.ConnectAsync(launch: false);
        return Documents.DocumentRegistry.DocReads - before;
    }

    /// <summary>Sets ISldWorks.CommandInProgress outside any call, as a server process that ended inside one leaves it.</summary>
    public static Task LeaveCommandInProgressAsync(SwSession s) =>
        s.Dispatcher.InvokeAsync("test_cip_left", _ => s.Attach(launch: false).CommandInProgress = true, TimeSpan.FromSeconds(30));

    /// <summary>Runs a SOLIDWORKS menu command (swCommands_e) as the user would, and returns the running command's page title.</summary>
    public static Task<string> RunCommandAsync(SwSession s, int command) =>
        s.Dispatcher.InvokeAsync("test_command", _ =>
        {
            var app = s.Attach(launch: false);
            app.RunCommand(command, "");
            Thread.Sleep(500); // the page opens after the command returns
            app.GetRunningCommandInfo(out int _, out string title, out bool _);
            return title ?? "";
        }, TimeSpan.FromSeconds(30));

    /// <summary>Walks every open document's features, which leaves as many COM objects to release after the call; returns how many.</summary>
    public static Task<int> WalkFeaturesAsync(SwSession s) =>
        s.RunAsync("test_walk", ctx =>
        {
            int n = 0;
            foreach (var d in ctx.App.Documents())
                for (var f = (object?)d.FirstFeature() as SolidWorks.Interop.sldworks.IFeature; f is not null;
                     f = (object?)f.GetNextFeature() as SolidWorks.Interop.sldworks.IFeature) n++;
            Thread.Sleep(100); // past the dispatcher's threshold for releasing them now
            return n;
        });

    /// <summary>Adds part files to an assembly in one raw call, 20 mm apart along x: many loaded documents, quickly.</summary>
    public static Task<int> AddComponentsRawAsync(SwSession s, string doc, IReadOnlyList<string> files) =>
        s.RunAsync("test_add_components", ctx =>
        {
            var xf = new double[16 * files.Count];
            for (int i = 0; i < files.Count; i++)
            {
                xf[16 * i] = xf[16 * i + 4] = xf[16 * i + 8] = xf[16 * i + 12] = 1;
                xf[16 * i + 9] = 0.02 * i;
            }
            var added = (object?)((SolidWorks.Interop.sldworks.IAssemblyDoc)ctx.Doc).AddComponents3(files.ToArray(), xf, files.Select(_ => "").ToArray());
            return (added as Array)?.Length ?? 0;
        }, RunOptions.Write(doc));

    /// <summary>The titles of all open documents.</summary>
    public static Task<List<string>> OpenTitlesAsync(SwSession s) =>
        s.RunAsync("test_titles", ctx => ctx.App.Documents().Select(ctx.Title).ToList());
}
