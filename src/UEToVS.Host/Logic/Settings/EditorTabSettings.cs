using System;
using System.Collections.Generic;
using System.Globalization;
using UEToVS.Host.Logic.Editing;
using UEToVS.UI.Logic;

namespace UEToVS.Host.Logic.Settings
{
    /// <summary>
    /// v0.11.4 设置 > 编辑 >“编辑器标签页”：标签页数量上限和到上限后先关哪个（参照 IDEA 的 Closing policy，用户 2026-12-06 要求默认 30）。
    /// 和 FileEncodingSettings 一样自成一处：HostSettingsSchema 调 <see cref="AddDescriptors"/> / <see cref="ToValues"/> / <see cref="TrySet"/>。
    /// VS 自己没有标签页数量上限，由 UEToVS 的 TabLimitFeature 实现。
    /// </summary>
    public static class EditorTabSettings
    {
        public const string EnabledKey = "editor.tabLimitEnabled";
        public const string LimitKey = "editor.tabLimit";
        public const string PolicyKey = "editor.tabClosePolicy";

        public static readonly string[] Keys = { EnabledKey, LimitKey, PolicyKey };

        public static void AddDescriptors(List<SettingDescriptor> list, string category)
        {
            const string g = "编辑器标签页", gEn = "Editor tabs";
            list.Add(new SettingDescriptor
            {
                Category = category, Key = EnabledKey, Kind = SettingKind.Bool, TitleZh = "限制标签页数量", TitleEn = "Limit the number of tabs",
                DescriptionZh = "像 IntelliJ IDEA 一样：打开新文件后标签页超过上限，就自动关掉多出来的。固定的、没保存的、当前的标签页和 VS 的预览标签页永远不关，预览标签页也不计数。",
                DescriptionEn = "Like IntelliJ IDEA: when opening a file takes the tabs over the limit, the extra ones are closed. Pinned, unsaved and current tabs and VS's preview tab are never closed, and the preview tab does not count.",
                Default = "true", GroupZh = g, GroupEn = gEn, Keywords = "tab limit tabs close idea rider 标签 标签页 上限 数量 关闭",
            });
            list.Add(new SettingDescriptor
            {
                Category = category, Key = LimitKey, Kind = SettingKind.Int, TitleZh = "标签页上限", TitleEn = "Tab limit",
                DescriptionZh = "所有文档标签页（含浮动出去的窗口）一共最多几个。改小后在下次打开文件时生效。",
                DescriptionEn = "How many document tabs may be open in total (floating windows included). Lowering it takes effect the next time a file opens.",
                Default = TabLimitPolicy.DefaultLimit.ToString(CultureInfo.InvariantCulture), GroupZh = g, GroupEn = gEn,
                Keywords = "tab limit 标签 上限 数量", Min = TabLimitPolicy.MinLimit, Max = TabLimitPolicy.MaxLimit,
            });
            list.Add(new SettingDescriptor
            {
                Category = category, Key = PolicyKey, Kind = SettingKind.Choice, TitleZh = "超过上限时", TitleEn = "When tabs exceed the limit",
                DescriptionZh = "关闭最久未使用的：关最久没切到过的标签页（IDEA 的 Close unused）。先关闭没有改动的：按打开顺序先关和 Git HEAD / P4 版本比没有改动的文件（IDEA 的 Close unchanged，改动按行号旁色条的结果判断），都有改动时再关最久未使用的。",
                DescriptionEn = "Close unused: the tab not switched to for the longest time (IDEA's Close unused). Close unchanged first: in opening order, files with no changes against Git HEAD / P4 (IDEA's Close unchanged, judged by the change bars), then the least recently used.",
                Default = nameof(TabClosePolicy.LeastRecentlyUsed), GroupZh = g, GroupEn = gEn, Keywords = "tab close policy unused unchanged 标签 关闭 最久 未使用 改动",
                Options = new[]
                {
                    new SettingOption(nameof(TabClosePolicy.LeastRecentlyUsed), "关闭最久未使用的", "Close unused"),
                    new SettingOption(nameof(TabClosePolicy.UnchangedFirst), "先关闭没有改动的", "Close unchanged first"),
                },
            });
        }

        public static void ToValues(HostSettings s, IDictionary<string, string> d)
        {
            d[EnabledKey] = s.TabLimitEnabled ? "true" : "false";
            d[LimitKey] = s.TabLimit.ToString(CultureInfo.InvariantCulture);
            d[PolicyKey] = s.TabClosePolicy.ToString();
        }

        public static bool TrySet(HostSettings s, string key, string v)
        {
            switch (key)
            {
                case EnabledKey: s.TabLimitEnabled = string.Equals(v, "true", StringComparison.OrdinalIgnoreCase); return true;
                case LimitKey:
                    s.TabLimit = int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n)
                        ? Math.Max(TabLimitPolicy.MinLimit, Math.Min(TabLimitPolicy.MaxLimit, n))
                        : TabLimitPolicy.DefaultLimit;
                    return true;
                case PolicyKey:
                    s.TabClosePolicy = Enum.TryParse(v, true, out TabClosePolicy p) && Enum.IsDefined(typeof(TabClosePolicy), p) ? p : TabClosePolicy.LeastRecentlyUsed;
                    return true;
                default: return false;
            }
        }

        public static void Describe(HostSettings s, IDictionary<string, object> d)
        {
            d["tabLimitEnabled"] = s.TabLimitEnabled;
            d["tabLimit"] = s.TabLimit;
            d["tabClosePolicy"] = s.TabClosePolicy.ToString();
        }
    }
}
