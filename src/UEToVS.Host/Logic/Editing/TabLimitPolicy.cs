using System;
using System.Collections.Generic;
using System.Linq;

namespace UEToVS.Host.Logic.Editing
{
    /// <summary>编辑器标签页超过上限时先关哪个（参照 IntelliJ IDEA 的 Closing policy）。</summary>
    public enum TabClosePolicy
    {
        /// <summary>IDEA“Close unused”：关最久没切到过的标签页（默认）。</summary>
        LeastRecentlyUsed = 0,

        /// <summary>IDEA“Close unchanged”：按打开顺序先关和版本库比没有改动的，都有改动时再按最久未使用。</summary>
        UnchangedFirst = 1,
    }

    /// <summary>一个文档标签页在挑选时用到的状态（宿主从 VS 的窗口框架上取）。</summary>
    public sealed class TabState
    {
        /// <summary>宿主自己的句柄（IVsWindowFrame），这里不看。</summary>
        public object Key { get; set; }

        public string Path { get; set; }

        /// <summary>第一次显示的序号；VS 恢复了但这次还没显示过的标签页是 0（当作最早打开的）。</summary>
        public long OpenedSeq { get; set; }

        /// <summary>最后一次成为活动文档的序号；没激活过是 0。</summary>
        public long LastActiveSeq { get; set; }

        /// <summary>在 VS 窗口枚举里的位置，序号相同时用它保持稳定。</summary>
        public int Order { get; set; }

        public bool Pinned { get; set; }

        /// <summary>有没保存的修改：永远不自动关（关了要弹保存对话框）。</summary>
        public bool Dirty { get; set; }

        /// <summary>预览标签页（VS 右侧那个临时标签）：不计数也不关。</summary>
        public bool Provisional { get; set; }

        /// <summary>当前活动的、刚打开的：不关。</summary>
        public bool Protected { get; set; }

        /// <summary>和 Git HEAD / P4 #have 比有没有改动；null = 不知道（没有版本信息或还没算出来），按没改动算。</summary>
        public bool? VcsChanged { get; set; }
    }

    /// <summary>
    /// v0.11.4 编辑器标签页数量上限（用户 2026-12-06 要求，参照 IDEA，默认 30）：打开新文件后标签页超过上限，就按策略关掉多出来的。
    /// 固定的、没保存的、当前的和预览标签页永远不关；能关的都不够时就少关几个（和 IDEA 一样不强求）。纯逻辑，单测覆盖。
    /// </summary>
    public static class TabLimitPolicy
    {
        public const int MinLimit = 1, MaxLimit = 500, DefaultLimit = 30;

        /// <summary>计入上限的标签页数（预览标签页不算）。</summary>
        public static int CountTabs(IEnumerable<TabState> tabs) => tabs.Count(t => !t.Provisional);

        public static bool CanClose(TabState t) => !t.Provisional && !t.Pinned && !t.Dirty && !t.Protected;

        /// <summary>要关掉的标签页，按关闭顺序；没超过上限时为空。</summary>
        public static List<TabState> ChooseToClose(IReadOnlyList<TabState> tabs, int limit, TabClosePolicy policy)
        {
            var result = new List<TabState>();
            if (tabs == null || tabs.Count == 0) return result;
            limit = Math.Max(MinLimit, limit);
            int excess = CountTabs(tabs) - limit;
            if (excess <= 0) return result;

            var lru = tabs.Where(CanClose)
                .OrderBy(t => t.LastActiveSeq).ThenBy(t => t.OpenedSeq).ThenBy(t => t.Order)
                .ToList();
            IEnumerable<TabState> ordered = lru;
            if (policy == TabClosePolicy.UnchangedFirst)
            {
                var unchanged = tabs.Where(t => CanClose(t) && t.VcsChanged != true)
                    .OrderBy(t => t.OpenedSeq).ThenBy(t => t.Order)
                    .ToList();
                ordered = unchanged.Concat(lru.Where(t => !unchanged.Contains(t)));
            }
            foreach (var t in ordered)
            {
                if (result.Count >= excess) break;
                result.Add(t);
            }
            return result;
        }
    }
}
