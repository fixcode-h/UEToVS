using System;
using UEToVS.Contracts;

namespace UEToVS.Host.Logic.Editing
{
    /// <summary>
    /// Copy Reference (IDEA Ctrl+Alt+Shift+C): the text that names the thing at the caret for a chat, a review or an AI
    /// prompt — the qualified name of the symbol under the caret ("AMyActor::BeginPlay"), otherwise where the caret is
    /// ("Source/MyGame/MyActor.cpp:120"). Pure.
    /// </summary>
    public static class CopyReferenceText
    {
        /// <param name="resolved">Symbol the engine resolved at the caret, or null.</param>
        /// <param name="line">Caret line, 0-based.</param>
        public static string For(SymbolInfo resolved, string filePath, string projectRoot, int line)
        {
            if (resolved != null && !string.IsNullOrEmpty(resolved.Name))
                return string.IsNullOrEmpty(resolved.Container) ? resolved.Name : resolved.Container + "::" + resolved.Name;
            if (string.IsNullOrEmpty(filePath)) return null;
            return RelativePath(filePath, projectRoot) + ":" + (Math.Max(0, line) + 1);
        }

        /// <summary>Path below <paramref name="root"/> with forward slashes; the file name alone for a file outside it.</summary>
        public static string RelativePath(string path, string root)
        {
            if (string.IsNullOrEmpty(path)) return string.Empty;
            string p = path.Replace('\\', '/');
            if (!string.IsNullOrEmpty(root))
            {
                string r = root.Replace('\\', '/').TrimEnd('/') + "/";
                if (p.Length > r.Length && p.StartsWith(r, StringComparison.OrdinalIgnoreCase)) return p.Substring(r.Length);
            }
            int slash = p.LastIndexOf('/');
            return slash < 0 ? p : p.Substring(slash + 1);
        }
    }
}
