using System.Collections.Generic;
using System.Linq;
using UEToVS.Host.Logic.Editing;
using UEToVS.Host.Logic.Settings;
using Xunit;

namespace UEToVS.Host.Logic.Tests
{
    public sealed class TabLimitTests
    {
        private static TabState Tab(string path, long opened, long active, bool pinned = false, bool dirty = false,
            bool provisional = false, bool isProtected = false, bool? vcs = null) =>
            new TabState
            {
                Key = path, Path = path, OpenedSeq = opened, LastActiveSeq = active, Order = (int)opened,
                Pinned = pinned, Dirty = dirty, Provisional = provisional, Protected = isProtected, VcsChanged = vcs,
            };

        private static string[] Close(IReadOnlyList<TabState> tabs, int limit, TabClosePolicy policy) =>
            TabLimitPolicy.ChooseToClose(tabs, limit, policy).Select(t => t.Path).ToArray();

        [Fact]
        public void UnderTheLimit_NothingCloses()
        {
            var tabs = new[] { Tab("a", 1, 1), Tab("b", 2, 2), Tab("c", 3, 3) };
            Assert.Empty(Close(tabs, 3, TabClosePolicy.LeastRecentlyUsed));
        }

        [Fact]
        public void LeastRecentlyUsed_ClosesTheOldestActivation()
        {
            // a 最先打开但刚切回去过；b 最久没用
            var tabs = new[] { Tab("a", 1, 10), Tab("b", 2, 3), Tab("c", 3, 5), Tab("d", 4, 11, isProtected: true) };
            Assert.Equal(new[] { "b" }, Close(tabs, 3, TabClosePolicy.LeastRecentlyUsed));
            Assert.Equal(new[] { "b", "c" }, Close(tabs, 2, TabClosePolicy.LeastRecentlyUsed));
        }

        [Fact]
        public void PinnedDirtyProtected_NeverClose_ProvisionalNotCounted()
        {
            var tabs = new[]
            {
                Tab("pinned", 1, 1, pinned: true), Tab("dirty", 2, 2, dirty: true), Tab("preview", 3, 3, provisional: true),
                Tab("old", 4, 4), Tab("current", 5, 9, isProtected: true),
            };
            Assert.Equal(4, TabLimitPolicy.CountTabs(tabs));
            Assert.Equal(new[] { "old" }, Close(tabs, 3, TabClosePolicy.LeastRecentlyUsed));
            // 能关的不够时少关，不动固定 / 未保存 / 当前的
            Assert.Equal(new[] { "old" }, Close(tabs, 1, TabClosePolicy.LeastRecentlyUsed));
        }

        [Fact]
        public void RestoredTabsNeverShown_AreTheOldest()
        {
            var tabs = new[] { Tab("shown", 5, 6), Tab("restored", 0, 0), Tab("new", 7, 7, isProtected: true) };
            Assert.Equal(new[] { "restored" }, Close(tabs, 2, TabClosePolicy.LeastRecentlyUsed));
        }

        [Fact]
        public void UnchangedFirst_OpeningOrder_ThenLeastRecentlyUsed()
        {
            var tabs = new[]
            {
                Tab("changedOld", 1, 1, vcs: true), Tab("clean", 2, 20, vcs: false), Tab("unknown", 3, 21),
                Tab("changed", 4, 2, vcs: true), Tab("current", 5, 30, isProtected: true),
            };
            Assert.Equal(new[] { "clean" }, Close(tabs, 4, TabClosePolicy.UnchangedFirst));
            Assert.Equal(new[] { "clean", "unknown", "changedOld" }, Close(tabs, 2, TabClosePolicy.UnchangedFirst));
            Assert.Equal(new[] { "changedOld" }, Close(tabs, 4, TabClosePolicy.LeastRecentlyUsed));
        }

        [Fact]
        public void Settings_Default30_RoundTrip_Clamped()
        {
            var schema = HostSettingsSchema.Build(8);
            Assert.Equal("true", schema.Single(x => x.Key == EditorTabSettings.EnabledKey).Default);
            Assert.Equal("30", schema.Single(x => x.Key == EditorTabSettings.LimitKey).Default);
            Assert.Equal("LeastRecentlyUsed", schema.Single(x => x.Key == EditorTabSettings.PolicyKey).Default);
            var defaults = new HostSettings();
            Assert.Equal(30, defaults.TabLimit);
            Assert.True(defaults.TabLimitEnabled);

            var s = HostSettingsSchema.Codec.FromValues(new Dictionary<string, string>
            {
                [EditorTabSettings.LimitKey] = "9999", [EditorTabSettings.PolicyKey] = "UnchangedFirst", [EditorTabSettings.EnabledKey] = "false",
            }, schema, new HostSettings());
            Assert.Equal(TabLimitPolicy.MaxLimit, s.TabLimit);
            Assert.Equal(TabClosePolicy.UnchangedFirst, s.TabClosePolicy);
            Assert.False(s.TabLimitEnabled);
            var v = HostSettingsSchema.Codec.ToValues(s);
            Assert.Equal("500", v[EditorTabSettings.LimitKey]);
            Assert.Equal("UnchangedFirst", v[EditorTabSettings.PolicyKey]);

            Assert.True(EditorTabSettings.TrySet(s, EditorTabSettings.LimitKey, "abc"));
            Assert.Equal(30, s.TabLimit);
            Assert.False(EditorTabSettings.TrySet(s, "editor.unknown", "x"));
        }
    }
}
