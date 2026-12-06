using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.TextManager.Interop;
using UEToVS.Core.Diagnostics;
using UEToVS.Host.Diagnostics;
using UEToVS.Host.Editor;
using UEToVS.Host.IntelliSense;
using UEToVS.Host.Logic.Editing;
using UEToVS.Host.Vcs;

namespace UEToVS.Host.Editing
{
    /// <summary>
    /// v0.11.4 编辑器标签页数量上限（设置 > 编辑 >“编辑器标签页”，参照 IntelliJ IDEA，默认 30）。VS 自己没有这个选项，所以在这里做：
    /// 记下每个文档窗口第一次显示和最后一次激活的序号（RDT 的 OnBeforeDocumentWindowShow + 活动文档变化，都是 VS 本来就发的事件，
    /// 不轮询），标签页数比上次多且超过上限时，在后台优先级上枚举一次文档窗口（几十个，微秒级）、按 <see cref="TabLimitPolicy"/> 关掉多出来的。
    /// 只在数量“变多”时才关：改小上限、恢复解决方案时带回来很多标签页都等到下次打开文件才收，不会切个标签就关掉一片。
    /// 解决方案正在打开时不动。没保存的文档不关，关之前再查一次。UI 线程。
    /// </summary>
    internal sealed class TabLimitFeature : IVsRunningDocTableEvents, IVsSelectionEvents
    {
        private static readonly Logger L = Log.For("Editing");
        private static TabLimitFeature _instance;

        private readonly Dictionary<IVsWindowFrame, Stamp> _stamps = new Dictionary<IVsWindowFrame, Stamp>();
        private IVsUIShell _shell;
        private IVsMonitorSelection _monitor;
        private IVsRunningDocumentTable4 _rdt4;
        private long _seq;
        private int _lastCount = -1;
        private DispatcherTimer _timer;
        private IVsWindowFrame _justOpened;

        private sealed class Stamp
        {
            public long Opened;
            public long Active;
        }

        public static void Initialize()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (_instance != null) return;
            var f = new TabLimitFeature
            {
                _shell = Package.GetGlobalService(typeof(SVsUIShell)) as IVsUIShell,
                _monitor = Package.GetGlobalService(typeof(SVsShellMonitorSelection)) as IVsMonitorSelection,
                _rdt4 = Package.GetGlobalService(typeof(SVsRunningDocumentTable)) as IVsRunningDocumentTable4,
            };
            var rdt = Package.GetGlobalService(typeof(SVsRunningDocumentTable)) as IVsRunningDocumentTable;
            if (f._shell == null || rdt == null || ErrorHandler.Failed(rdt.AdviseRunningDocTableEvents(f, out _)))
            {
                L.Warn("editor.tabLimit.advise.failed", "Cannot watch document windows; the tab limit is unavailable");
                return;
            }
            if (f._monitor != null) f._monitor.AdviseSelectionEvents(f, out _);
            _instance = f;
            L.Debug("editor.tabLimit.ready", null);
        }

        public int OnBeforeDocumentWindowShow(uint docCookie, int fFirstShow, IVsWindowFrame pFrame)
        {
            if (pFrame == null) return VSConstants.S_OK;
            Safe.Execute(L, "editor.tabLimit.show", () =>
            {
                var st = StampOf(pFrame);
                st.Active = ++_seq;
                if (fFirstShow != 0)
                {
                    _justOpened = pFrame;
                    Schedule();
                }
            });
            return VSConstants.S_OK;
        }

        public int OnElementValueChanged(uint elementid, object varValueOld, object varValueNew)
        {
            if (elementid != (uint)VSConstants.VSSELELEMID.SEID_DocumentFrame || !(varValueNew is IVsWindowFrame frame)) return VSConstants.S_OK;
            Safe.Execute(L, "editor.tabLimit.activate", () =>
            {
                StampOf(frame).Active = ++_seq;
                // 预览标签页被编辑后会转成普通标签页，不会再有“第一次显示”，这里补一次检查（数量没变多就什么都不做）。
                Schedule();
            });
            return VSConstants.S_OK;
        }

        private Stamp StampOf(IVsWindowFrame frame)
        {
            if (!_stamps.TryGetValue(frame, out var st))
            {
                st = new Stamp { Opened = ++_seq };
                _stamps[frame] = st;
            }
            return st;
        }

        private void Schedule()
        {
            var s = IntelliSenseContext.Settings;
            if (s == null || !s.TabLimitEnabled) return;
            // 不在 VS 正在显示窗口的回调里关别的窗口：等这次显示做完、空下来再说；连续打开很多文件时只检查一次。
            if (_timer == null)
            {
                _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(50) };
                _timer.Tick += (o, e) =>
                {
                    _timer.Stop();
                    Safe.Execute(L, "editor.tabLimit.enforce", Enforce);
                };
            }
            if (!_timer.IsEnabled) _timer.Start();
        }

        private void Enforce()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var s = IntelliSenseContext.Settings;
            var justOpened = _justOpened;
            _justOpened = null;
            if (s == null || !s.TabLimitEnabled) return;

            var tabs = Snapshot(justOpened, s.TabClosePolicy == TabClosePolicy.UnchangedFirst);
            int count = TabLimitPolicy.CountTabs(tabs);
            bool grew = _lastCount >= 0 && count > _lastCount;
            _lastCount = count;
            if (!grew || count <= s.TabLimit || KnownUIContexts.SolutionOpeningContext.IsActive) return;

            var victims = TabLimitPolicy.ChooseToClose(tabs, s.TabLimit, s.TabClosePolicy);
            int closed = 0;
            var files = new List<string>();
            foreach (var t in victims)
            {
                var frame = (IVsWindowFrame)t.Key;
                if (IsDirty(frame)) continue; // 刚刚又改了：不关，也不弹保存框
                if (ErrorHandler.Succeeded(frame.CloseFrame((uint)__FRAMECLOSE.FRAMECLOSE_PromptSave)))
                {
                    closed++;
                    _stamps.Remove(frame);
                    if (files.Count < 10) files.Add(t.Path);
                }
            }
            _lastCount = count - closed;
            L.Info("editor.tabLimit.closed", null, ("tabs", count), ("limit", s.TabLimit), ("policy", s.TabClosePolicy.ToString()),
                ("wanted", count - s.TabLimit), ("closed", closed), ("files", string.Join("|", files)));
        }

        /// <summary>当前所有文档窗口的状态；顺带清掉已经关掉的窗口的记录。</summary>
        private List<TabState> Snapshot(IVsWindowFrame justOpened, bool wantVcs)
        {
            var tabs = new List<TabState>();
            var alive = new HashSet<IVsWindowFrame>();
            object active = null;
            _monitor?.GetCurrentElementValue((uint)VSConstants.VSSELELEMID.SEID_DocumentFrame, out active);
            if (ErrorHandler.Failed(_shell.GetDocumentWindowEnum(out IEnumWindowFrames e)) || e == null) return tabs;
            var one = new IVsWindowFrame[1];
            int order = 0;
            while (e.Next(1, one, out uint fetched) == VSConstants.S_OK && fetched == 1)
            {
                var frame = one[0];
                if (frame == null) continue;
                alive.Add(frame);
                _stamps.TryGetValue(frame, out var st);
                tabs.Add(new TabState
                {
                    Key = frame,
                    Path = Prop(frame, (int)__VSFPROPID.VSFPROPID_pszMkDocument) as string,
                    OpenedSeq = st?.Opened ?? 0,
                    LastActiveSeq = st?.Active ?? 0,
                    Order = order++,
                    Pinned = Prop(frame, (int)__VSFPROPID5.VSFPROPID_IsPinned) is bool pinned && pinned,
                    Provisional = Prop(frame, (int)__VSFPROPID5.VSFPROPID_IsProvisional) is bool prov && prov,
                    Dirty = IsDirty(frame),
                    Protected = ReferenceEquals(frame, justOpened) || ReferenceEquals(frame, active),
                    VcsChanged = wantVcs ? VcsChangedOf(frame) : null,
                });
            }
            if (alive.Count < _stamps.Count)
            {
                var gone = new List<IVsWindowFrame>();
                foreach (var k in _stamps.Keys) if (!alive.Contains(k)) gone.Add(k);
                foreach (var k in gone) _stamps.Remove(k);
            }
            return tabs;
        }

        private static object Prop(IVsWindowFrame frame, int id) =>
            ErrorHandler.Succeeded(frame.GetProperty(id, out object v)) ? v : null;

        /// <summary>VS 恢复了但还没显示过的标签页：文档还没加载，取 DocData 会把它加载进来，所以不碰。</summary>
        private static bool Pending(IVsWindowFrame frame) =>
            Prop(frame, (int)__VSFPROPID6.VSFPROPID_PendingInitialization) is bool pending && pending;

        private bool IsDirty(IVsWindowFrame frame)
        {
            try
            {
                if (Pending(frame)) return false; // 没加载就不可能有未保存的修改
                var c = Prop(frame, (int)__VSFPROPID.VSFPROPID_DocCookie);
                uint cookie = c is uint u ? u : c is int i ? unchecked((uint)i) : 0;
                if (_rdt4 != null && cookie != 0) return _rdt4.IsDocumentDirty(cookie);
                if (Prop(frame, (int)__VSFPROPID.VSFPROPID_DocData) is IVsPersistDocData pdd &&
                    ErrorHandler.Succeeded(pdd.IsDocDataDirty(out int dirty)))
                    return dirty != 0;
                return false;
            }
            catch (COMException)
            {
                return true; // 说不准就当没保存：宁可不关
            }
        }

        /// <summary>用行号旁色条已经算好的结果判断，不为这个再跑 git / p4；没有结果时返回 null（按没改动算）。</summary>
        private static bool? VcsChangedOf(IVsWindowFrame frame)
        {
            if (Pending(frame) || !(Prop(frame, (int)__VSFPROPID.VSFPROPID_DocData) is IVsTextBuffer lines)) return null;
            var buffer = EditorServices.Adapters?.GetDocumentBuffer(lines);
            if (buffer == null || !buffer.Properties.TryGetProperty(typeof(VcsDocument), out VcsDocument doc) || doc == null || !doc.Ready)
                return null;
            return doc.Hunks.Count > 0;
        }

        // ---- 用不到的事件
        public int OnAfterFirstDocumentLock(uint docCookie, uint dwRDTLockType, uint dwReadLocksRemaining, uint dwEditLocksRemaining) => VSConstants.S_OK;
        public int OnBeforeLastDocumentUnlock(uint docCookie, uint dwRDTLockType, uint dwReadLocksRemaining, uint dwEditLocksRemaining) => VSConstants.S_OK;
        public int OnAfterSave(uint docCookie) => VSConstants.S_OK;
        public int OnAfterAttributeChange(uint docCookie, uint grfAttribs) => VSConstants.S_OK;
        public int OnAfterDocumentWindowHide(uint docCookie, IVsWindowFrame pFrame) => VSConstants.S_OK;

        public int OnSelectionChanged(IVsHierarchy pHierOld, uint itemidOld, IVsMultiItemSelect pMISOld, ISelectionContainer pSCOld,
                                      IVsHierarchy pHierNew, uint itemidNew, IVsMultiItemSelect pMISNew, ISelectionContainer pSCNew) => VSConstants.S_OK;

        public int OnCmdUIContextChanged(uint dwCmdUICookie, int fActive) => VSConstants.S_OK;
    }
}
