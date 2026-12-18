using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using UEToVS.Contracts;
using UEToVS.Core.Diagnostics;
using UEToVS.Host.Editor;
using UEToVS.Host.Logic.Actions;
using UEToVS.Host.Logic.Commands;
using UEToVS.Host.Logic.Editing;
using UEToVS.Host.Logic.Localization;
using UEToVS.Host.Navigation;
using UEToVS.Host.Shell;
using UEToVS.Host.Snippets;
using UEToVS.Host.Vcs;
using Task = System.Threading.Tasks.Task;

namespace UEToVS.Host.Editing
{
    /// <summary>
    /// v0.12.0 editing helpers modelled on IDEA: Copy Reference, Complete Current Statement, Unwrap, Compare with
    /// Clipboard. Each works on the active editor at the moment of the command (nothing in the background); what to
    /// change is decided by the pure classes in Logic/Editing (CopyReferenceText, StatementCompleter, Unwrapper).
    /// </summary>
    internal static class IdeaEditingFeatures
    {
        private static readonly Logger L = Log.For("Editing");

        /// <summary>Unwrap scans the document text; above this size it only looks at a window around the caret.</summary>
        private const int Window = 400_000;

        public static void Register(ActionRegistry registry)
        {
            bool InEditor(ActionContext ctx) => ctx.ActiveDocumentPath != null;
            registry.Register(new DelegateAction(CommandCatalog.ActionIds.CopyReference, IdeaStrings.CmdCopyReference, ActionCategory.Navigation,
                ctx => CopyReferenceAsync(), InEditor, null, IdeaStrings.KwCopyReference));
            registry.Register(new DelegateAction(CommandCatalog.ActionIds.CompleteStatement, IdeaStrings.CmdCompleteStatement, ActionCategory.Refactoring,
                ctx => CompleteStatementAsync(), InEditor, null, IdeaStrings.KwCompleteStatement));
            registry.Register(new DelegateAction(CommandCatalog.ActionIds.Unwrap, IdeaStrings.CmdUnwrap, ActionCategory.Refactoring,
                ctx => UnwrapAsync(), InEditor, null, IdeaStrings.KwUnwrap));
            registry.Register(new DelegateAction(CommandCatalog.ActionIds.CompareWithClipboard, IdeaStrings.CmdCompareWithClipboard, ActionCategory.Navigation,
                ctx => CompareWithClipboardAsync(), InEditor, null, IdeaStrings.KwCompareClipboard));
        }

        // ================================================================== copy reference

        public static async Task CopyReferenceAsync()
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var view = EditorServices.ActiveView();
            if (view == null || view.IsClosed) return;
            string path = EditorServices.FilePath(view.TextBuffer);
            int line = view.Caret.Position.BufferPosition.GetContainingLine().LineNumber;
            SymbolInfo resolved = null;
            var engine = NavigationContext.Engine;
            if (engine != null && EditorServices.IsCpp(view.TextBuffer))
            {
                var caret = await EditorServices.CaretRequestAsync(view);
                if (caret != null)
                {
                    var nav = await engine.NavigateAsync(new NavigationRequest { Caret = caret, Kind = NavigationKind.Declaration }, NavigationContext.Disposal);
                    if (nav.Ok) resolved = nav.Value.Resolved;
                }
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            }
            var package = HostPackage.Instance;
            string uproject = package?.Unreal?.ProjectFile;
            string root = uproject != null ? Path.GetDirectoryName(uproject) : package?.SolutionDirectory;
            string text = CopyReferenceText.For(resolved, path, root, line);
            L.Info("edit.copyReference", null, ("symbol", resolved != null), ("kind", resolved?.Kind.ToString()), ("copied", text != null));
            if (text == null)
            {
                VsStatusBar.SetText(IdeaStrings.NothingToCopy);
                return;
            }
            try
            {
                System.Windows.Clipboard.SetDataObject(text, true);
                VsStatusBar.SetText(IdeaStrings.Copied(text));
            }
            catch (Exception ex)
            {
                // another process holds the clipboard open
                L.Warn("edit.copyReference.failed", "Cannot write the clipboard", ex);
            }
        }

        // ================================================================== complete statement / unwrap

        private static bool Writable(IWpfTextView view, Span span)
        {
            if (!view.Options.GetOptionValue(DefaultTextViewOptions.ViewProhibitUserInputId) && !view.TextBuffer.IsReadOnly(span) &&
                !EngineReadOnlyState.For(view.TextBuffer).Locked) return true;
            VsStatusBar.SetText(IdeaStrings.ReadOnly);
            return false;
        }

        public static async Task CompleteStatementAsync()
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var view = EditorServices.ActiveView();
            if (view == null || view.IsClosed) return;
            var snapshot = view.TextSnapshot;
            var line = view.Caret.Position.BufferPosition.GetContainingLine();
            if (!Writable(view, line.Extent.Span)) return;
            string text = line.GetText();
            string next = line.LineNumber + 1 < snapshot.LineCount ? snapshot.GetLineFromLineNumber(line.LineNumber + 1).GetText() : null;
            var (unit, newline) = SnippetSession.Format(view, line);
            var r = StatementCompleter.Complete(text, next, unit, newline);
            int start = line.Start.Position;
            if (!string.Equals(r.Text, text, StringComparison.Ordinal))
            {
                using (var edit = view.TextBuffer.CreateEdit())
                {
                    edit.Replace(line.Extent.Span, r.Text);
                    edit.Apply();
                }
            }
            var now = view.TextBuffer.CurrentSnapshot;
            var caret = new SnapshotPoint(now, Math.Min(now.Length, start + r.Caret));
            view.Selection.Clear();
            view.Caret.MoveTo(caret);
            view.ViewScroller.EnsureSpanVisible(new SnapshotSpan(caret, 0));
            L.Debug("edit.completeStatement", null, ("kind", r.Kind), ("added", r.Text.Length - text.Length));
        }

        public static async Task UnwrapAsync()
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var view = EditorServices.ActiveView();
            if (view == null || view.IsClosed) return;
            var sw = Stopwatch.StartNew();
            var snapshot = view.TextSnapshot;
            int caret = view.Caret.Position.BufferPosition.Position;
            int offset = 0;
            string text;
            if (snapshot.Length > Window)
            {
                offset = Math.Max(0, caret - Window / 2);
                offset = snapshot.GetLineFromPosition(offset).Start.Position;
                text = snapshot.GetText(offset, Math.Min(snapshot.Length, offset + Window) - offset);
            }
            else text = snapshot.GetText();
            var e = Unwrapper.Find(text, caret - offset, out var refusal);
            L.Info("edit.unwrap", null, ("keyword", e?.Keyword), ("refusal", refusal.ToString()), ("removed", e == null ? 0 : e.Length - e.Text.Length),
                   ("ms", Math.Round(sw.Elapsed.TotalMilliseconds, 1)));
            if (e == null)
            {
                VsStatusBar.SetText(IdeaStrings.CannotUnwrap(refusal));
                return;
            }
            var span = new Span(offset + e.Start, e.Length);
            if (!Writable(view, span)) return;
            using (var edit = view.TextBuffer.CreateEdit())
            {
                edit.Replace(span, e.Text);
                edit.Apply();
            }
            var now = view.TextBuffer.CurrentSnapshot;
            var point = new SnapshotPoint(now, Math.Min(now.Length, span.Start));
            view.Selection.Clear();
            view.Caret.MoveTo(point);
            view.ViewScroller.EnsureSpanVisible(new SnapshotSpan(point, 0));
            VsStatusBar.SetText(IdeaStrings.Unwrapped(e.Keyword));
        }

        // ================================================================== compare with clipboard

        public static async Task CompareWithClipboardAsync()
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var view = EditorServices.ActiveView();
            if (view == null || view.IsClosed) return;
            string clipboard = null;
            try
            {
                if (System.Windows.Clipboard.ContainsText()) clipboard = System.Windows.Clipboard.GetText();
            }
            catch (Exception ex)
            {
                L.Warn("edit.compareClipboard.read.failed", "Cannot read the clipboard", ex);
            }
            if (string.IsNullOrEmpty(clipboard))
            {
                VsStatusBar.SetText(IdeaStrings.ClipboardEmpty);
                return;
            }
            bool selection = !view.Selection.IsEmpty;
            string mine = selection ? view.Selection.StreamSelectionSpan.SnapshotSpan.GetText() : view.TextSnapshot.GetText();
            string name = Path.GetFileName(EditorServices.FilePath(view.TextBuffer) ?? "file.txt");
            bool same = string.Equals(mine.Replace("\r\n", "\n"), clipboard.Replace("\r\n", "\n"), StringComparison.Ordinal);
            L.Info("edit.compareClipboard", null, ("selection", selection), ("chars", mine.Length), ("clipboardChars", clipboard.Length), ("same", same));
            if (same)
            {
                VsStatusBar.SetText(IdeaStrings.SameAsClipboard);
                return;
            }
            string stem = Path.GetFileNameWithoutExtension(name), ext = Path.GetExtension(name);
            await VcsDiffWindow.ShowTextsAsync(stem + "@editor" + ext, mine, stem + "@clipboard" + ext, clipboard, IdeaStrings.CompareCaption(name),
                                               selection ? IdeaStrings.SelectionLabel(name) : name, IdeaStrings.ClipboardLabel);
        }
    }
}
