using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using UEToVS.Contracts;
using UEToVS.Core.Diagnostics;
using UEToVS.Host.Editor;
using UEToVS.Host.Engine;
using UEToVS.Host.Integration;
using UEToVS.Host.IntelliSense;
using UEToVS.Host.Logic.Actions;
using UEToVS.Host.Logic.Commands;
using UEToVS.Host.Logic.IntelliSense;
using UEToVS.Host.Logic.Localization;
using UEToVS.Host.Logic.Navigation;
using UEToVS.Host.Search;
using UEToVS.Host.Shell;
using UEToVS.UI.Molecules;
using UEToVS.UI.Patterns;
using UEToVS.UI.Shells;
using Task = System.Threading.Tasks.Task;

namespace UEToVS.Host.Navigation
{
    /// <summary>
    /// v0.12.0 navigation helpers modelled on IDEA: Previous / Next Function, Go to Super Method / Base Class, Method
    /// Hierarchy, Next / Previous Problem in File. Each runs only when its command is invoked (no background work); the
    /// choices are made by the pure classes in Logic/Navigation/IdeaNavigation.cs.
    /// </summary>
    internal static class IdeaNavigationFeatures
    {
        private static readonly Logger L = Log.For("Navigation");
        private static readonly LatestRequestGate Gate = new LatestRequestGate();
        private static readonly object ProblemsKey = typeof(IdeaNavigationFeatures);
        private static ChooserPopup<SymbolInfo> _superChooser;
        private static ChooserPopup<MethodHierarchyRow> _hierarchyChooser;

        /// <summary>At most this many base classes are asked for the method (deep UObject chains are about 8).</summary>
        private const int MaxAncestors = 24;

        public static void Register(ActionRegistry registry)
        {
            bool Available(ActionContext ctx) => ctx.IsUnrealSolution && ctx.ActiveDocumentPath != null;
            registry.Register(new DelegateAction(CommandCatalog.ActionIds.PreviousFunction, IdeaStrings.CmdPreviousFunction, ActionCategory.Navigation,
                ctx => StepFunctionAsync(false), Available, null, IdeaStrings.KwFunctionStep));
            registry.Register(new DelegateAction(CommandCatalog.ActionIds.NextFunction, IdeaStrings.CmdNextFunction, ActionCategory.Navigation,
                ctx => StepFunctionAsync(true), Available, null, IdeaStrings.KwFunctionStep));
            registry.Register(new DelegateAction(CommandCatalog.ActionIds.GoToSuper, IdeaStrings.CmdGoToSuper, ActionCategory.Navigation,
                ctx => GoToSuperAsync(), Available, null, IdeaStrings.KwSuper));
            registry.Register(new DelegateAction(CommandCatalog.ActionIds.MethodHierarchy, IdeaStrings.CmdMethodHierarchy, ActionCategory.Navigation,
                ctx => MethodHierarchyAsync(), Available, null, IdeaStrings.KwMethodHierarchy));
            registry.Register(new DelegateAction(CommandCatalog.ActionIds.NextProblem, IdeaStrings.CmdNextProblem, ActionCategory.Navigation,
                ctx => StepProblemAsync(true), Available, null, IdeaStrings.KwProblem));
            registry.Register(new DelegateAction(CommandCatalog.ActionIds.PreviousProblem, IdeaStrings.CmdPreviousProblem, ActionCategory.Navigation,
                ctx => StepProblemAsync(false), Available, null, IdeaStrings.KwProblem));
        }

        private static IWpfTextView ActiveCppView()
        {
            var view = EditorServices.ActiveView();
            if (view != null && !view.IsClosed && EditorServices.IsCpp(view.TextBuffer)) return view;
            VsStatusBar.SetText(NavStrings.NoActiveCppEditor);
            return null;
        }

        private static bool Report(EngineCallStatus status)
        {
            if (status == EngineCallStatus.Ok) return true;
            string msg = EngineCallText.ForStatus(status);
            if (msg != null) VsStatusBar.SetText(msg);
            return false;
        }

        // ================================================================== previous / next function

        public static async Task StepFunctionAsync(bool forward)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var view = ActiveCppView();
            if (view == null) return;
            var (gen, ct) = Gate.Begin(NavigationContext.Disposal);
            var snapshot = view.TextSnapshot;
            var caret = await EditorServices.CaretRequestAsync(view);
            var engine = NavigationContext.Engine;
            var r = engine == null || caret == null
                ? EngineCallResult<CaretContextResponse>.Fail(EngineCallStatus.Unavailable, 0)
                : await engine.GetCaretContextAsync(caret, ct);
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (!Gate.IsCurrent(gen) || view.IsClosed || !Report(r.Status)) return;
            var target = FunctionStepper.Step(r.Value.FileSymbols, caret.Line, forward);
            L.Info("nav.functionStep", null, ("forward", forward), ("found", target != null), ("symbols", r.Value.FileSymbols.Count), ("ms", Math.Round(r.ElapsedMs, 1)));
            if (target == null)
            {
                VsStatusBar.SetText(IdeaStrings.NoFunction(forward));
                return;
            }
            MoveCaret(view, snapshot, target.Location.Line, target.Location.Column);
        }

        /// <summary>Moves the caret inside the same document (no navigation-history entry: these are small steps, as in IDEA).</summary>
        private static void MoveCaret(IWpfTextView view, ITextSnapshot answeredFor, int line, int column)
        {
            var snapshot = view.TextSnapshot;
            if (line < 0 || line >= answeredFor.LineCount) return;
            var l = answeredFor.GetLineFromLineNumber(line);
            var point = new SnapshotPoint(answeredFor, l.Start.Position + Math.Max(0, Math.Min(column, l.Length)));
            if (snapshot != answeredFor) point = point.TranslateTo(snapshot, PointTrackingMode.Negative); // typed while the engine answered
            view.Selection.Clear();
            view.Caret.MoveTo(point);
            view.ViewScroller.EnsureSpanVisible(new SnapshotSpan(point, 0), EnsureSpanVisibleOptions.AlwaysCenter);
        }

        // ================================================================== super method / method hierarchy

        /// <summary>The member function the caret is in (or on, in a class body) and its class.</summary>
        private sealed class MethodAtCaret
        {
            public CaretRequest Caret;
            public SymbolInfo Function;
            /// <summary>Enclosing type when the caret is not in a function.</summary>
            public SymbolInfo Type;
        }

        private static async Task<MethodAtCaret> ResolveAsync(EngineClient engine, IWpfTextView view, CancellationToken ct)
        {
            var caret = await EditorServices.CaretRequestAsync(view);
            if (caret == null) return null;
            var m = new MethodAtCaret { Caret = caret };
            var ctx = await engine.GetCaretContextAsync(caret, ct);
            if (!ctx.Ok) return m;
            m.Function = ScopeModel.CurrentFunction(ctx.Value);
            m.Type = ScopeModel.CurrentType(ctx.Value);
            if (m.Function == null && m.Type != null)
            {
                // in a class body the caret can be on a member function's declaration (no body, so no function scope)
                var nav = await engine.NavigateAsync(new NavigationRequest { Caret = caret, Kind = NavigationKind.Declaration }, ct);
                var s = nav.Ok ? nav.Value.Resolved : null;
                if (s != null && SymbolPresentation.IsFunction(s.Kind) && string.Equals(s.Container ?? string.Empty, ScopeModel.Qualify(m.Type), StringComparison.Ordinal))
                    m.Function = s;
            }
            return m;
        }

        private static TypeHierarchyRequest BasesOf(string qualifiedType)
        {
            int sep = qualifiedType.LastIndexOf("::", StringComparison.Ordinal);
            return new TypeHierarchyRequest
            {
                TypeName = sep < 0 ? qualifiedType : qualifiedType.Substring(sep + 2),
                Container = sep < 0 ? null : qualifiedType.Substring(0, sep),
                Direction = HierarchyDirection.Bases,
            };
        }

        /// <summary>Declarations of <paramref name="method"/> in the base classes, nearest base first; only the nearest when <paramref name="all"/> is false.</summary>
        private static async Task<List<SymbolInfo>> BaseDeclarationsAsync(EngineClient engine, SymbolInfo method, List<SymbolInfo> ancestors, bool all, CancellationToken ct)
        {
            var result = new List<SymbolInfo>();
            foreach (var type in ancestors)
            {
                ct.ThrowIfCancellationRequested();
                var found = await EngineQueries.FindSymbolsAsync(engine, method.Name, ScopeModel.Qualify(type), ct);
                var inType = SuperMethods.InType(found, type, method);
                if (inType.Count == 0) continue;
                result.AddRange(inType);
                if (!all) break;
            }
            return result;
        }

        public static async Task GoToSuperAsync()
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var view = ActiveCppView();
            if (view == null) return;
            var engine = NavigationContext.Engine;
            if (engine == null)
            {
                Report(EngineCallStatus.Unavailable);
                return;
            }
            var anchor = EditorServices.AnchorAt(view);
            var (gen, ct) = Gate.Begin(NavigationContext.Disposal);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                var m = await ResolveAsync(engine, view, ct);
                if (!Gate.IsCurrent(gen) || m == null) return;
                string typeKey = m.Function != null ? m.Function.Container : m.Type == null ? null : ScopeModel.Qualify(m.Type);
                if (string.IsNullOrEmpty(typeKey))
                {
                    VsStatusBar.SetText(IdeaStrings.NotInClass);
                    return;
                }
                var hierarchy = await engine.GetTypeHierarchyAsync(BasesOf(typeKey), ct);
                if (!Gate.IsCurrent(gen)) return;
                if (!hierarchy.Ok)
                {
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                    Report(hierarchy.Status);
                    return;
                }
                List<SymbolInfo> targets;
                string title, none;
                if (m.Function != null)
                {
                    targets = await BaseDeclarationsAsync(engine, m.Function, SuperMethods.Ancestors(hierarchy.Value, MaxAncestors), false, ct);
                    title = IdeaStrings.ChooseSuper(m.Function.Name);
                    none = IdeaStrings.NoSuperMethod(SymbolPresentation.QualifiedName(m.Function));
                }
                else
                {
                    // not in a function: the direct base classes
                    targets = hierarchy.Value.Bases.Where(b => b?.Symbol?.Location != null).Select(b => b.Symbol).ToList();
                    title = IdeaStrings.ChooseBase(typeKey);
                    none = IdeaStrings.NoBaseClass(typeKey);
                }
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (!Gate.IsCurrent(gen)) return;
                L.Info("nav.super", null, ("method", m.Function != null), ("targets", targets.Count), ("ms", Math.Round(sw.Elapsed.TotalMilliseconds, 1)));
                if (targets.Count == 0)
                {
                    VsStatusBar.SetText(none + (hierarchy.Value.IndexReady ? string.Empty : NavStrings.IndexNotReady));
                    return;
                }
                var target = targets[0];
                if (targets.Count > 1)
                {
                    if (_superChooser == null) _superChooser = new ChooserPopup<SymbolInfo>("uetovs.super.chooser", SymbolRow, new System.Windows.Size(620, 320));
                    _superChooser.OwnerHandle = VsMainWindow.Handle;
                    var picked = await _superChooser.ShowAsync(targets, anchor, title, SymbolPresentation.QualifiedName);
                    if (!picked.Chosen) return;
                    target = picked.Item;
                }
                await NavigationService.Instance.JumpToAsync(NavigationPresenters.ToLocation(target.Location), "goToSuper");
            }
            catch (OperationCanceledException)
            {
                L.Debug("nav.super.canceled", null);
            }
        }

        public static async Task MethodHierarchyAsync()
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var view = ActiveCppView();
            if (view == null) return;
            var engine = NavigationContext.Engine;
            if (engine == null)
            {
                Report(EngineCallStatus.Unavailable);
                return;
            }
            var anchor = EditorServices.AnchorAt(view);
            var (gen, ct) = Gate.Begin(NavigationContext.Disposal);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                var m = await ResolveAsync(engine, view, ct);
                if (!Gate.IsCurrent(gen) || m == null) return;
                if (m.Function == null || string.IsNullOrEmpty(m.Function.Container))
                {
                    VsStatusBar.SetText(IdeaStrings.NotInClass);
                    return;
                }
                var hierarchy = await engine.GetTypeHierarchyAsync(BasesOf(m.Function.Container), ct);
                if (!Gate.IsCurrent(gen)) return;
                var bases = hierarchy.Ok
                    ? await BaseDeclarationsAsync(engine, m.Function, SuperMethods.Ancestors(hierarchy.Value, MaxAncestors), true, ct)
                    : new List<SymbolInfo>();
                // Overrides: the engine's "go to implementation" of the method, asked at the method's own name.
                var overrides = new List<SymbolInfo>();
                var at = MethodNameCaret(m);
                if (at != null)
                {
                    var nav = await engine.NavigateAsync(new NavigationRequest { Caret = at, Kind = NavigationKind.Implementation }, ct);
                    if (nav.Ok) overrides = nav.Value.Targets.Where(t => t?.Symbol?.Location != null && t.Role == NavigationTargetRole.Override).Select(t => t.Symbol).ToList();
                }
                var rows = SuperMethods.Rows(bases, m.Function, overrides);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (!Gate.IsCurrent(gen)) return;
                L.Info("nav.methodHierarchy", null, ("bases", bases.Count), ("overrides", overrides.Count), ("ms", Math.Round(sw.Elapsed.TotalMilliseconds, 1)));
                string name = SymbolPresentation.QualifiedName(m.Function);
                if (rows.Count <= 1)
                {
                    VsStatusBar.SetText(IdeaStrings.OnlyThisMethod(name));
                    return;
                }
                if (_hierarchyChooser == null) _hierarchyChooser = new ChooserPopup<MethodHierarchyRow>("uetovs.methodHierarchy", HierarchyRowPresenter, new System.Windows.Size(660, 420));
                _hierarchyChooser.OwnerHandle = VsMainWindow.Handle;
                var picked = await _hierarchyChooser.ShowAsync(rows, anchor, IdeaStrings.MethodHierarchyTitle(name), r => SymbolPresentation.QualifiedName(r.Symbol));
                if (picked.Chosen) await NavigationService.Instance.JumpToAsync(NavigationPresenters.ToLocation(picked.Item.Symbol.Location), "methodHierarchy");
            }
            catch (OperationCanceledException)
            {
                L.Debug("nav.methodHierarchy.canceled", null);
            }
        }

        /// <summary>The caret request moved onto the method's name (same document), so the engine resolves the method and not what the caret was on.</summary>
        private static CaretRequest MethodNameCaret(MethodAtCaret m)
        {
            var loc = m.Function?.Location;
            if (loc == null || !string.Equals(loc.FilePath, m.Caret.FilePath, StringComparison.OrdinalIgnoreCase)) return null;
            return new CaretRequest { FilePath = m.Caret.FilePath, Line = loc.Line, Column = loc.Column, Text = m.Caret.Text, TextVersion = m.Caret.TextVersion };
        }

        private static readonly IItemPresenter<SymbolInfo> SymbolRow = new DelegatePresenter<SymbolInfo>((s, row) =>
        {
            row.Glyph = SymbolPresentation.GlyphFor(s);
            row.Primary = SymbolPresentation.QualifiedName(s);
            row.Secondary = !string.IsNullOrEmpty(s.Signature) ? s.Signature : SymbolPresentation.ModuleAndOrigin(s.Module, s.Origin);
            row.Right = SymbolPresentation.ShortLocation(s.Location);
        }, s => true);

        private static readonly IItemPresenter<MethodHierarchyRow> HierarchyRowPresenter = new DelegatePresenter<MethodHierarchyRow>((r, row) =>
        {
            row.Glyph = SymbolPresentation.GlyphFor(r.Symbol);
            row.Primary = SymbolPresentation.QualifiedName(r.Symbol);
            row.Secondary = IdeaStrings.Role(r.Role) + " · " + SymbolPresentation.ModuleAndOrigin(r.Symbol.Module, r.Symbol.Origin);
            row.Right = SymbolPresentation.ShortLocation(r.Symbol.Location);
            row.IsDimmed = r.Role == MethodRole.Current;
        }, r => true);

        // ================================================================== next / previous problem

        /// <summary>Diagnostics of the whole document for one text version (the squiggle tagger only asks for the visible lines).</summary>
        private sealed class ProblemCache
        {
            public int Version = -1;
            public List<CodeDiagnostic> Items = new List<CodeDiagnostic>();
        }

        public static async Task StepProblemAsync(bool forward)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var view = ActiveCppView();
            if (view == null) return;
            if (!IntelliSenseContext.DiagnosticsActive)
            {
                VsStatusBar.SetText(IdeaStrings.DiagnosticsOff);
                return;
            }
            var engine = NavigationContext.Engine;
            if (engine == null)
            {
                Report(EngineCallStatus.Unavailable);
                return;
            }
            var snapshot = view.TextSnapshot;
            var cache = view.Properties.GetOrCreateSingletonProperty(ProblemsKey, () => new ProblemCache());
            var sw = System.Diagnostics.Stopwatch.StartNew();
            bool asked = false;
            if (cache.Version != snapshot.Version.VersionNumber)
            {
                asked = true;
                var (gen, ct) = Gate.Begin(NavigationContext.Disposal);
                var capture = IntelliSenseEditor.CaptureAt(view.TextBuffer, view.Caret.Position.BufferPosition);
                if (capture == null) return;
                string path = EditorServices.FilePath(view.TextBuffer);
                var settings = IntelliSenseContext.Settings;
                var request = new CodeDiagnosticsRequest
                {
                    StartLine = 0, EndLine = Math.Max(0, snapshot.LineCount - 1), UnsavedFiles = OpenCppDocuments.UnsavedExcept(path),
                    CheckDeprecated = settings.DeprecationHints, CheckNaming = settings.NamingConventionCheck, DisabledRules = settings.DisabledDiagnosticRules(),
                };
                request.Document = await Task.Run(capture, ct);
                var r = await engine.GetDiagnosticsAsync(request, ct);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (!Gate.IsCurrent(gen) || view.IsClosed || !Report(r.Status)) return;
                cache.Items = r.Value.Items ?? new List<CodeDiagnostic>();
                cache.Version = snapshot.Version.VersionNumber;
            }
            // + what the editor's own tagger marks on top of the engine (include / module checks of the visible lines)
            var spans = new List<(CodeDiagnostic Item, SnapshotSpan Span)>();
            var seen = new HashSet<(int, int, string)>();
            foreach (var d in cache.Items)
            {
                if (d == null || d.Line < 0 || d.Line >= snapshot.LineCount) continue;
                var line = snapshot.GetLineFromLineNumber(d.Line);
                int column = Math.Max(0, Math.Min(d.Column, line.Length));
                int length = Math.Max(0, Math.Min(d.Length, line.Length - column));
                if (seen.Add((d.Line, column, d.Code))) spans.Add((d, new SnapshotSpan(snapshot, line.Start.Position + column, length)));
            }
            var tagger = CodeDiagnosticsTagger.For(view);
            if (tagger != null)
                foreach (var t in tagger.Spans(view.TextSnapshot))
                {
                    var line = t.Span.Start.GetContainingLine();
                    if (t.Span.Snapshot == snapshot && seen.Add((line.LineNumber, t.Span.Start.Position - line.Start.Position, t.Item.Code))) spans.Add(t);
                }
            var stops = spans.Select(s => (s.Span.Start.Position, s.Item.Severity)).ToList();
            int index = ProblemStepper.Step(stops, view.Caret.Position.BufferPosition.Position, forward);
            L.Info("nav.problemStep", null, ("forward", forward), ("problems", spans.Count), ("asked", asked), ("found", index >= 0), ("ms", Math.Round(sw.Elapsed.TotalMilliseconds, 1)));
            if (index < 0)
            {
                VsStatusBar.SetText(IdeaStrings.NoProblems);
                return;
            }
            var target = spans[index];
            var top = target.Item.Severity;
            var same = stops.Where(s => s.Severity == top).Select(s => s.Position).OrderBy(p => p).ToList();
            view.Selection.Clear();
            view.Caret.MoveTo(target.Span.Start);
            view.ViewScroller.EnsureSpanVisible(target.Span, EnsureSpanVisibleOptions.AlwaysCenter);
            VsStatusBar.SetText(IdeaStrings.Problem(same.IndexOf(target.Span.Start.Position) + 1, same.Count, target.Item.Code + " " + CodeDiagnosticText.Message(target.Item)));
        }
    }
}
