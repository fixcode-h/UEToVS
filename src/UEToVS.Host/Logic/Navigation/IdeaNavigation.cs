using System;
using System.Collections.Generic;
using System.Linq;
using UEToVS.Contracts;

namespace UEToVS.Host.Logic.Navigation
{
    /// <summary>
    /// Previous / Next Function (IDEA Alt+Up / Alt+Down): the function declarations of the document are the stops. Going
    /// back from inside a body lands on that function's own first line, as in IDEA. Pure.
    /// </summary>
    public static class FunctionStepper
    {
        /// <summary>The function to move to from <paramref name="caretLine"/> (0-based), or null at the first / last one.</summary>
        public static SymbolInfo Step(IEnumerable<SymbolInfo> fileSymbols, int caretLine, bool forward)
        {
            SymbolInfo best = null;
            foreach (var s in fileSymbols ?? Enumerable.Empty<SymbolInfo>())
            {
                if (s?.Location == null || !SymbolPresentation.IsFunction(s.Kind)) continue;
                int line = s.Location.Line;
                if (forward)
                {
                    if (line > caretLine && (best == null || line < best.Location.Line)) best = s;
                }
                else if (line < caretLine && (best == null || line > best.Location.Line)) best = s;
            }
            return best;
        }
    }

    /// <summary>Where a method stands in a method hierarchy list.</summary>
    public enum MethodRole : byte
    {
        Base = 0,
        Current = 1,
        Override = 2,
    }

    public sealed class MethodHierarchyRow
    {
        public SymbolInfo Symbol { get; set; }
        public MethodRole Role { get; set; }

        public override string ToString() => Role + " " + SymbolPresentation.QualifiedName(Symbol);
    }

    /// <summary>
    /// Go to Super Method (IDEA Ctrl+U) and Method Hierarchy (Ctrl+Shift+H): which base classes to look in, in which
    /// order, and which of the symbols found there is the method. The engine supplies the type hierarchy and the symbols
    /// by name; this picks. Pure.
    /// </summary>
    public static class SuperMethods
    {
        /// <summary>Base classes of the hierarchy's root, nearest first (breadth-first, each once); unresolved bases are skipped.</summary>
        public static List<SymbolInfo> Ancestors(TypeHierarchyResponse hierarchy, int max = 24)
        {
            var result = new List<SymbolInfo>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var level = hierarchy?.Bases ?? new List<TypeHierarchyNode>();
            while (level.Count > 0 && result.Count < max)
            {
                var next = new List<TypeHierarchyNode>();
                foreach (var n in level)
                {
                    if (n == null) continue;
                    if (n.Symbol != null && !string.IsNullOrEmpty(n.Symbol.Name) && seen.Add(ScopeModel.Qualify(n.Symbol)) && result.Count < max) result.Add(n.Symbol);
                    if (n.Children != null) next.AddRange(n.Children);
                }
                level = next;
            }
            return result;
        }

        /// <summary>
        /// The declarations of <paramref name="method"/> in <paramref name="type"/> among <paramref name="found"/> (symbols
        /// with that name): callables whose container is the type; the declaration rather than the out-of-line body; of
        /// several overloads those with the same number of parameters when that tells them apart.
        /// </summary>
        public static List<SymbolInfo> InType(IEnumerable<SymbolInfo> found, SymbolInfo type, SymbolInfo method)
        {
            var result = new List<SymbolInfo>();
            if (found == null || type == null || method == null) return result;
            string qualified = ScopeModel.Qualify(type);
            foreach (var s in found)
            {
                if (s == null || !SymbolPresentation.IsFunction(s.Kind) || !string.Equals(s.Name, method.Name, StringComparison.Ordinal)) continue;
                string c = s.Container ?? string.Empty;
                if (!string.Equals(c, qualified, StringComparison.Ordinal) && !string.Equals(c, type.Name ?? string.Empty, StringComparison.Ordinal)) continue;
                result.Add(s);
            }
            var declarations = result.Where(s => !s.IsDefinition).ToList();
            if (declarations.Count > 0) result = declarations;
            int want = ParameterCount(method.Signature);
            if (result.Count > 1 && want >= 0)
            {
                var same = result.Where(s => ParameterCount(s.Signature) == want).ToList();
                if (same.Count > 0) result = same;
            }
            return result;
        }

        /// <summary>Number of parameters in a rendered signature ("void F(int32 A, TMap&lt;K, V&gt; B)" = 2); -1 when it has no parameter list.</summary>
        public static int ParameterCount(string signature)
        {
            if (string.IsNullOrEmpty(signature)) return -1;
            int open = signature.IndexOf('(');
            if (open < 0) return -1;
            int depth = 0, count = 0;
            bool any = false;
            for (int i = open; i < signature.Length; i++)
            {
                char c = signature[i];
                if (c == '(' || c == '<' || c == '[' || c == '{') depth++;
                else if (c == ')' || c == '>' || c == ']' || c == '}')
                {
                    if (--depth == 0) break;
                }
                else if (c == ',' && depth == 1) count++;
                else if (!char.IsWhiteSpace(c) && depth >= 1) any = true;
            }
            if (!any) return 0;
            string inner = signature.Substring(open + 1).TrimStart();
            if (inner.StartsWith("void)", StringComparison.Ordinal)) return 0;
            return count + 1;
        }

        /// <summary>The list of a method hierarchy: declarations in base classes (furthest first), the method itself, then its overrides.</summary>
        public static List<MethodHierarchyRow> Rows(IEnumerable<SymbolInfo> nearestFirstBases, SymbolInfo current, IEnumerable<SymbolInfo> overrides)
        {
            var rows = new List<MethodHierarchyRow>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string Key(SymbolInfo s) => (s.Location?.FilePath ?? string.Empty) + "|" + (s.Location?.Line ?? -1) + "|" + ScopeModel.Qualify(s);
            foreach (var b in (nearestFirstBases ?? Enumerable.Empty<SymbolInfo>()).Reverse())
                if (b != null && seen.Add(Key(b))) rows.Add(new MethodHierarchyRow { Symbol = b, Role = MethodRole.Base });
            if (current != null && seen.Add(Key(current))) rows.Add(new MethodHierarchyRow { Symbol = current, Role = MethodRole.Current });
            foreach (var o in overrides ?? Enumerable.Empty<SymbolInfo>())
                if (o != null && seen.Add(Key(o))) rows.Add(new MethodHierarchyRow { Symbol = o, Role = MethodRole.Override });
            return rows;
        }
    }

    /// <summary>
    /// Next / Previous Problem in the file (IDEA F2 / Shift+F2): errors first — warnings and hints are only stops when the
    /// file has no error — and past the last one it starts again from the top. Pure.
    /// </summary>
    public static class ProblemStepper
    {
        /// <summary>Index into <paramref name="items"/> of the problem to move to from <paramref name="caret"/>, or -1 when there is none.</summary>
        public static int Step(IReadOnlyList<(int Start, CodeDiagnosticSeverity Severity)> items, int caret, bool forward)
        {
            if (items == null || items.Count == 0) return -1;
            var top = CodeDiagnosticSeverity.Info;
            foreach (var i in items)
                if (i.Severity > top) top = i.Severity;
            int best = -1, wrap = -1;
            for (int i = 0; i < items.Count; i++)
            {
                if (items[i].Severity != top) continue;
                int s = items[i].Start;
                if (forward)
                {
                    if (s > caret && (best < 0 || s < items[best].Start)) best = i;
                    if (wrap < 0 || s < items[wrap].Start) wrap = i;
                }
                else
                {
                    if (s < caret && (best < 0 || s > items[best].Start)) best = i;
                    if (wrap < 0 || s > items[wrap].Start) wrap = i;
                }
            }
            return best >= 0 ? best : wrap;
        }
    }
}
