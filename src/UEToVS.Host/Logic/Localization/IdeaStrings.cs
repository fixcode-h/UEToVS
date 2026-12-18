using UEToVS.Core.Localization;
using UEToVS.Host.Logic.Editing;
using UEToVS.Host.Logic.Navigation;

namespace UEToVS.Host.Logic.Localization
{
    /// <summary>
    /// User-visible strings of the v0.12.0 IDEA-style helpers (copy reference, previous / next function, super method,
    /// method hierarchy, next / previous problem, complete statement, unwrap, compare with clipboard). Pure.
    /// </summary>
    public static class IdeaStrings
    {
        // ---- commands (the same titles as CommandCatalog) ----
        public static string CmdCopyReference => Loc.T("复制引用", "Copy Reference");
        public static string CmdPreviousFunction => Loc.T("上一个函数", "Previous Function");
        public static string CmdNextFunction => Loc.T("下一个函数", "Next Function");
        public static string CmdGoToSuper => Loc.T("转到父类方法 / 基类", "Go to Super Method / Base Class");
        public static string CmdMethodHierarchy => Loc.T("方法层次", "Method Hierarchy");
        public static string CmdNextProblem => Loc.T("当前文件的下一个问题", "Next Problem in File");
        public static string CmdPreviousProblem => Loc.T("当前文件的上一个问题", "Previous Problem in File");
        public static string CmdCompleteStatement => Loc.T("补全当前语句", "Complete Current Statement");
        public static string CmdUnwrap => Loc.T("解除包围", "Unwrap");
        public static string CmdCompareWithClipboard => Loc.T("与剪贴板比较", "Compare with Clipboard");

        // ---- Find Action keywords ----
        public static readonly string[] KwCopyReference = { "copy reference", "qualified name", "fqn", "copy path", "复制引用", "完整名字", "路径" };
        public static readonly string[] KwFunctionStep = { "previous function", "next function", "method", "上一个函数", "下一个函数", "方法" };
        public static readonly string[] KwSuper = { "super method", "base class", "parent", "override", "父类", "基类", "重写" };
        public static readonly string[] KwMethodHierarchy = { "method hierarchy", "overrides", "方法层次", "重写" };
        public static readonly string[] KwProblem = { "next problem", "previous problem", "error", "warning", "下一个问题", "上一个问题", "错误", "警告" };
        public static readonly string[] KwCompleteStatement = { "complete statement", "semicolon", "braces", "补全语句", "分号", "花括号" };
        public static readonly string[] KwUnwrap = { "unwrap", "remove braces", "解除包围", "去掉花括号" };
        public static readonly string[] KwCompareClipboard = { "compare with clipboard", "diff", "剪贴板比较", "对比" };

        // ---- status bar ----
        public static string Copied(string text) => Loc.F("UEToVS：已复制 {0}", "UEToVS: copied {0}", text);
        public static string NothingToCopy => Loc.T("UEToVS：这里没有可复制的引用", "UEToVS: nothing to copy a reference to here");
        public static string NoFunction(bool forward) => forward
            ? Loc.T("UEToVS：后面没有函数了", "UEToVS: no function after this one")
            : Loc.T("UEToVS：前面没有函数了", "UEToVS: no function before this one");
        public static string NotInClass => Loc.T("UEToVS：光标不在类或类的成员函数里", "UEToVS: the caret is not in a class or a member function");
        public static string NoSuperMethod(string method) => Loc.F("UEToVS：基类里没有找到 {0}", "UEToVS: no {0} found in the base classes", method);
        public static string NoBaseClass(string type) => Loc.F("UEToVS：{0} 没有基类（或基类不在索引里）", "UEToVS: {0} has no base class (or it is not indexed)", type);
        public static string ChooseSuper(string name) => Loc.F("“{0}”在基类里的声明", "Declarations of '{0}' in base classes", name);
        public static string ChooseBase(string type) => Loc.F("“{0}”的基类", "Base classes of '{0}'", type);
        public static string MethodHierarchyTitle(string method) => Loc.F("“{0}”的方法层次", "Method hierarchy of '{0}'", method);
        public static string OnlyThisMethod(string method) => Loc.F("UEToVS：{0} 在基类和派生类里都没有同名函数", "UEToVS: {0} has no counterpart in base or derived classes", method);
        public static string Role(MethodRole role)
        {
            switch (role)
            {
                case MethodRole.Base: return Loc.T("基类", "base");
                case MethodRole.Override: return Loc.T("重写", "override");
                default: return Loc.T("当前", "current");
            }
        }

        public static string NoProblems => Loc.T("UEToVS：当前文件没有标出的问题", "UEToVS: no problems marked in this file");
        public static string DiagnosticsOff => Loc.T("UEToVS：代码检查没有开启（设置 > 代码检查）", "UEToVS: code inspections are off (Settings > Inspections)");
        public static string Problem(int index, int total, string message) => Loc.F("问题 {0}/{1}：{2}", "Problem {0}/{1}: {2}", index, total, message);

        public static string ReadOnly => Loc.T("UEToVS：这个文件是只读的", "UEToVS: this file is read-only");
        public static string Unwrapped(string keyword) => keyword == "{}"
            ? Loc.T("UEToVS：已去掉这对花括号", "UEToVS: removed the braces")
            : Loc.F("UEToVS：已去掉 {0}", "UEToVS: removed the {0}", keyword);
        public static string CannotUnwrap(UnwrapRefusal why)
        {
            switch (why)
            {
                case UnwrapRefusal.HasCompanion:
                    return Loc.T("UEToVS：这个代码块带 else / catch / do-while / #else，不能直接解除", "UEToVS: this block has an else / catch / do-while / #else and cannot simply be unwrapped");
                case UnwrapRefusal.NotAStatementBlock:
                    return Loc.T("UEToVS：光标所在的花括号是函数、类或初始化列表，不能解除", "UEToVS: the braces around the caret belong to a function, a class or an initializer");
                default:
                    return Loc.T("UEToVS：光标不在代码块里", "UEToVS: the caret is not inside a block");
            }
        }

        public static string ClipboardEmpty => Loc.T("UEToVS：剪贴板里没有文字", "UEToVS: the clipboard holds no text");
        public static string SameAsClipboard => Loc.T("UEToVS：和剪贴板里的内容完全一样", "UEToVS: identical to the clipboard");
        public static string ClipboardLabel => Loc.T("剪贴板", "Clipboard");
        public static string SelectionLabel(string file) => Loc.F("{0}（选中部分）", "{0} (selection)", file);
        public static string CompareCaption(string file) => Loc.F("{0} ↔ 剪贴板", "{0} ↔ Clipboard", file);
    }
}
