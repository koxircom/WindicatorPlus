using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using UIAutomationClientInterop;

namespace WindicatorPlus
{
    public struct NativeProbeRawResult
    {
        public Rectangle ObservedChevronRect;
        public int ValidButtonsCount;
        public int MaxAppRight;

        public NativeProbeRawResult(Rectangle observedChevronRect, int validButtonsCount, int maxAppRight)
        {
            ObservedChevronRect = observedChevronRect;
            ValidButtonsCount = validButtonsCount;
            MaxAppRight = maxAppRight;
        }
    }

    public class NativeTaskbarAutomation : IDisposable
    {
        private static readonly Guid ClsidCUIAutomation8 = new Guid("E22AD333-B25F-460C-83D0-0581107395C9");

        public const uint DEFAULT_TIMEOUT_MS = 150;
        public const long STEP_BUDGET_MS = 700;

        public const int UIA_BoundingRectanglePropertyId = 30001;
        public const int UIA_ControlTypePropertyId = 30003;
        public const int UIA_NamePropertyId = 30005;
        public const int UIA_AutomationIdPropertyId = 30011;
        public const int UIA_ClassNamePropertyId = 30012;
        public const int UIA_ButtonControlTypeId = 50000;

        private IUIAutomation2 _uia;
        private IUIAutomationCacheRequest _buttonCacheRequest;
        private IUIAutomationCacheRequest _chevronDiscoverCacheRequest;
        private IUIAutomationCacheRequest _chevronRefreshCacheRequest;
        private IUIAutomationCondition _btnCond;
        private IUIAutomationCondition _repeaterCond;
        private IUIAutomationCondition _frameCond;
        private IUIAutomationCondition _chevronCond;
        private readonly List<object> _ownedComObjects = new List<object>(16);

        private IntPtr _cachedTaskbarHwnd = IntPtr.Zero;
        private IntPtr _cachedTrayHwnd = IntPtr.Zero;
        private IUIAutomationElement _cachedContainer;
        private IUIAutomationElement _cachedChevron;
        private bool _disposed;

        public uint ConnectionTimeout
        {
            get { return _uia != null ? _uia.ConnectionTimeout : 0; }
        }

        public uint TransactionTimeout
        {
            get { return _uia != null ? _uia.TransactionTimeout : 0; }
        }

        public NativeTaskbarAutomation()
        {
            try
            {
                Type uiaType = Type.GetTypeFromCLSID(ClsidCUIAutomation8, true);
                object rawObj = Activator.CreateInstance(uiaType);
                _uia = rawObj as IUIAutomation2;
                if (_uia == null)
                {
                    if (rawObj != null && Marshal.IsComObject(rawObj))
                    {
                        Marshal.ReleaseComObject(rawObj);
                    }
                    throw new InvalidOperationException("CLSID_CUIAutomation8 does not implement IUIAutomation2");
                }

                _uia.ConnectionTimeout = DEFAULT_TIMEOUT_MS;
                _uia.TransactionTimeout = DEFAULT_TIMEOUT_MS;

                if (_uia.ConnectionTimeout != DEFAULT_TIMEOUT_MS || _uia.TransactionTimeout != DEFAULT_TIMEOUT_MS)
                {
                    throw new InvalidOperationException(string.Format(
                        "Failed to set UIA timeouts to {0}ms; readback: conn={1}, trans={2}",
                        DEFAULT_TIMEOUT_MS, _uia.ConnectionTimeout, _uia.TransactionTimeout));
                }

                _buttonCacheRequest = _uia.CreateCacheRequest();
                _buttonCacheRequest.AddProperty(UIA_ControlTypePropertyId);
                _buttonCacheRequest.AddProperty(UIA_AutomationIdPropertyId);
                _buttonCacheRequest.AddProperty(UIA_ClassNamePropertyId);
                _buttonCacheRequest.AddProperty(UIA_NamePropertyId);
                _buttonCacheRequest.AddProperty(UIA_BoundingRectanglePropertyId);
                _buttonCacheRequest.AutomationElementMode = AutomationElementMode.AutomationElementMode_None;

                _chevronDiscoverCacheRequest = _uia.CreateCacheRequest();
                _chevronDiscoverCacheRequest.AddProperty(UIA_BoundingRectanglePropertyId);
                _chevronDiscoverCacheRequest.AutomationElementMode = AutomationElementMode.AutomationElementMode_Full;

                _chevronRefreshCacheRequest = _uia.CreateCacheRequest();
                _chevronRefreshCacheRequest.AddProperty(UIA_BoundingRectanglePropertyId);
                _chevronRefreshCacheRequest.AutomationElementMode = AutomationElementMode.AutomationElementMode_None;

                _btnCond = TrackOwned(_uia.CreatePropertyCondition(UIA_ControlTypePropertyId, UIA_ButtonControlTypeId));
                _repeaterCond = TrackOwned(_uia.CreatePropertyCondition(UIA_AutomationIdPropertyId, "TaskbarFrameRepeater"));
                _frameCond = TrackOwned(_uia.CreatePropertyCondition(UIA_AutomationIdPropertyId, "TaskbarFrame"));

                var cls = TrackOwned(_uia.CreatePropertyCondition(UIA_ClassNamePropertyId, "SystemTray.ChevronIcon"));
                var zh = TrackOwned(_uia.CreatePropertyCondition(UIA_NamePropertyId, "显示隐藏的图标"));
                var en = TrackOwned(_uia.CreatePropertyCondition(UIA_NamePropertyId, "Show hidden icons"));
                var names = TrackOwned(_uia.CreateOrCondition(zh, en));
                var identity = TrackOwned(_uia.CreateOrCondition(cls, names));
                _chevronCond = TrackOwned(_uia.CreateAndCondition(_btnCond, identity));
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private T TrackOwned<T>(T comObj) where T : class
        {
            if (comObj != null && Marshal.IsComObject(comObj))
            {
                _ownedComObjects.Add(comObj);
            }
            return comObj;
        }

        private void InvalidateChevronCache()
        {
            if (_cachedChevron != null)
            {
                if (Marshal.IsComObject(_cachedChevron))
                {
                    try { Marshal.ReleaseComObject(_cachedChevron); } catch { }
                }
                _cachedChevron = null;
            }
            _cachedTrayHwnd = IntPtr.Zero;
        }

        private void InvalidateContainerCache()
        {
            if (_cachedContainer != null)
            {
                if (Marshal.IsComObject(_cachedContainer))
                {
                    try { Marshal.ReleaseComObject(_cachedContainer); } catch { }
                }
                _cachedContainer = null;
            }
            _cachedTaskbarHwnd = IntPtr.Zero;
        }

        public static void CheckBudget(Stopwatch sw, string stage)
        {
            if (sw != null && sw.ElapsedMilliseconds > STEP_BUDGET_MS)
            {
                throw new TimeoutException(string.Format("Step budget exceeded: {0}ms at stage {1}", sw.ElapsedMilliseconds, stage));
            }
        }

        private sealed class RcwTracker : IDisposable
        {
            private readonly List<object> _tracked = new List<object>(128);

            public T Track<T>(T comObj) where T : class
            {
                if (comObj == null || !Marshal.IsComObject(comObj))
                {
                    return comObj;
                }

                for (int i = 0; i < _tracked.Count; i++)
                {
                    if (object.ReferenceEquals(_tracked[i], comObj))
                    {
                        return comObj;
                    }
                }

                _tracked.Add(comObj);
                return comObj;
            }

            public void Dispose()
            {
                for (int i = _tracked.Count - 1; i >= 0; i--)
                {
                    object obj = _tracked[i];
                    if (obj != null && Marshal.IsComObject(obj))
                    {
                        try
                        {
                            Marshal.ReleaseComObject(obj);
                        }
                        catch { }
                    }
                }
                _tracked.Clear();
            }
        }

        public NativeProbeRawResult ProbeTaskbarElements(
            IntPtr hTaskbar,
            int trayLeft,
            Stopwatch probeStopwatch,
            out string currentStage)
        {
            return ProbeTaskbarElements(hTaskbar, IntPtr.Zero, trayLeft, probeStopwatch, out currentStage);
        }

        public NativeProbeRawResult ProbeTaskbarElements(
            IntPtr hTaskbar,
            IntPtr hTray,
            int trayLeft,
            Stopwatch probeStopwatch,
            out string currentStage)
        {
            if (_disposed || _uia == null)
            {
                throw new ObjectDisposedException("NativeTaskbarAutomation");
            }

            currentStage = "FindChevron";
            Rectangle observedChevronRect = Rectangle.Empty;
            int validButtonsCount = 0;
            int maxAppRight = 0;

            CheckBudget(probeStopwatch, "PreProbe");

            using (RcwTracker tracker = new RcwTracker())
            {
                if (hTaskbar != _cachedTaskbarHwnd)
                {
                    InvalidateContainerCache();
                }
                if (hTray != _cachedTrayHwnd)
                {
                    InvalidateChevronCache();
                }

                IUIAutomationElement taskbarElem = null;
                IUIAutomationTreeWalker walker = null;

                // Stage 1: Find Chevron (优先 Win10 原生按钮，其次复用缓存的 Win11 Chevron COM 节点，最后才做树遍历)
                currentStage = "FindChevron";
                // 1.1 针对 Windows 10: TrayNotifyWnd 内部直接含有 Win32 原生 "Button" 窗口
                if (hTray != IntPtr.Zero)
                {
                    IntPtr hWin10Btn = NativeMethods.FindWindowEx(hTray, IntPtr.Zero, "Button", null);
                    if (hWin10Btn != IntPtr.Zero && NativeMethods.IsWindowVisible(hWin10Btn))
                    {
                        NativeMethods.RECT rcBtn;
                        if (NativeMethods.GetWindowRect(hWin10Btn, out rcBtn))
                        {
                            int bw = rcBtn.Right - rcBtn.Left;
                            int bh = rcBtn.Bottom - rcBtn.Top;
                            if (bw > 0 && bh > 0)
                            {
                                observedChevronRect = new Rectangle(rcBtn.Left, rcBtn.Top, bw, bh);
                            }
                        }
                    }
                }

                // 1.2 Fast-path: 直接对缓存的 Chevron 元素读取最新 BoundingRectangle（零树遍历）
                if (observedChevronRect.IsEmpty && _cachedChevron != null && _cachedTrayHwnd == hTray)
                {
                    try
                    {
                        CheckBudget(probeStopwatch, "RefreshCachedChevron");
                        IUIAutomationElement refreshed = tracker.Track(_cachedChevron.BuildUpdatedCache(_chevronRefreshCacheRequest));
                        if (refreshed != null)
                        {
                            currentStage = "readChevron";
                            tagRECT rect = refreshed.CachedBoundingRectangle;
                            if (rect.right > rect.left && rect.bottom > rect.top)
                            {
                                observedChevronRect = Rectangle.FromLTRB(rect.left, rect.top, rect.right, rect.bottom);
                            }
                            else
                            {
                                InvalidateChevronCache();
                            }
                        }
                        else
                        {
                            InvalidateChevronCache();
                        }
                    }
                    catch
                    {
                        InvalidateChevronCache();
                    }
                }

                if (observedChevronRect.IsEmpty && hTray != IntPtr.Zero)
                {
                    IUIAutomationElement trayElem = tracker.Track(_uia.ElementFromHandle(hTray));
                    if (trayElem != null)
                    {
                        observedChevronRect = FindChevronButtonInternal(trayElem, hTray, probeStopwatch, ref currentStage);
                    }
                }

                if (observedChevronRect.IsEmpty)
                {
                    CheckBudget(probeStopwatch, "FindChevronShellFallback");
                    taskbarElem = tracker.Track(_uia.ElementFromHandle(hTaskbar));
                    if (taskbarElem == null)
                    {
                        throw new InvalidOperationException("AutomationElementNull from Shell_TrayWnd handle");
                    }
                    observedChevronRect = FindChevronButtonInternal(taskbarElem, hTray, probeStopwatch, ref currentStage);
                }
                CheckBudget(probeStopwatch, "FindChevronCompleted");

                // Stage 2 & 3: 优先复用已缓存的 TaskbarFrameRepeater/TaskbarFrame 容器，直接枚举其子按钮
                currentStage = "EnumerateButtons";
                bool usedCachedContainer = false;
                if (_cachedContainer != null && _cachedTaskbarHwnd == hTaskbar)
                {
                    try
                    {
                        EnumerateContainerButtons(_cachedContainer, trayLeft, tracker, probeStopwatch, ref currentStage, out validButtonsCount, out maxAppRight);
                        if (validButtonsCount > 0)
                        {
                            usedCachedContainer = true;
                        }
                        else
                        {
                            InvalidateContainerCache();
                        }
                    }
                    catch
                    {
                        InvalidateContainerCache();
                        validButtonsCount = 0;
                        maxAppRight = 0;
                    }
                }

                IntPtr hWin10TaskList = IntPtr.Zero;
                if (!usedCachedContainer)
                {
                    currentStage = "FindRepeater";
                    if (taskbarElem == null)
                    {
                        taskbarElem = tracker.Track(_uia.ElementFromHandle(hTaskbar));
                        if (taskbarElem == null)
                        {
                            throw new InvalidOperationException("AutomationElementNull from Shell_TrayWnd handle");
                        }
                        CheckBudget(probeStopwatch, "ElementFromHandle");
                    }
                    if (walker == null)
                    {
                        walker = tracker.Track(_uia.ControlViewWalker);
                    }

                    IUIAutomationElement targetContainer = FindTaskbarFrameRepeaterInternal(taskbarElem, probeStopwatch);
                    if (targetContainer != null)
                    {
                        InvalidateContainerCache();
                        _cachedContainer = targetContainer;
                        _cachedTaskbarHwnd = hTaskbar;
                    }
                    else
                    {
                        // 仅在无 Win11 XAML 容器时回退探测 Windows 10 原生任务栏应用列表窗口 (MSTaskListWClass)
                        IntPtr hReBar = NativeMethods.FindWindowEx(hTaskbar, IntPtr.Zero, "ReBarWindow32", null);
                        if (hReBar != IntPtr.Zero)
                        {
                            IntPtr hTaskSw = NativeMethods.FindWindowEx(hReBar, IntPtr.Zero, "MSTaskSwWClass", null);
                            if (hTaskSw != IntPtr.Zero)
                            {
                                hWin10TaskList = NativeMethods.FindWindowEx(hTaskSw, IntPtr.Zero, "MSTaskListWClass", null);
                            }
                        }
                        if (hWin10TaskList == IntPtr.Zero)
                        {
                            hWin10TaskList = NativeMethods.FindWindowEx(hTaskbar, IntPtr.Zero, "MSTaskListWClass", null);
                        }

                        if (hWin10TaskList != IntPtr.Zero)
                        {
                            targetContainer = tracker.Track(_uia.ElementFromHandle(hWin10TaskList));
                        }
                    }
                    CheckBudget(probeStopwatch, "FindRepeaterCompleted");

                    currentStage = "EnumerateButtons";
                    if (targetContainer != null)
                    {
                        EnumerateContainerButtons(targetContainer, trayLeft, tracker, probeStopwatch, ref currentStage, out validButtonsCount, out maxAppRight);
                    }
                }

                // 4.1 针对 Windows 10 的安全回退保障：若未单独枚举到子按钮但 Win10 任务栏存在，使用其物理右边界
                if (validButtonsCount == 0 && hWin10TaskList != IntPtr.Zero)
                {
                    NativeMethods.RECT rcTaskList;
                    if (NativeMethods.GetWindowRect(hWin10TaskList, out rcTaskList))
                    {
                        if (rcTaskList.Right > 0 && rcTaskList.Right <= trayLeft)
                        {
                            maxAppRight = rcTaskList.Right;
                            validButtonsCount = 1;
                        }
                    }
                }

                return new NativeProbeRawResult(observedChevronRect, validButtonsCount, maxAppRight);
            }
        }

        private void EnumerateContainerButtons(
            IUIAutomationElement targetContainer,
            int trayLeft,
            RcwTracker tracker,
            Stopwatch probeStopwatch,
            ref string currentStage,
            out int validButtonsCount,
            out int maxAppRight)
        {
            validButtonsCount = 0;
            maxAppRight = 0;

            IUIAutomationElementArray buttons = tracker.Track(targetContainer.FindAllBuildCache(
                TreeScope.TreeScope_Children,
                _btnCond,
                _buttonCacheRequest));

            CheckBudget(probeStopwatch, "FindAllBuildCacheCompleted");

            if (buttons != null)
            {
                int count = buttons.Length;
                for (int i = 0; i < count; i++)
                {
                    CheckBudget(probeStopwatch, "ProcessAppButton[" + i + "]");
                    currentStage = "ProcessAppButton";

                    IUIAutomationElement btn = tracker.Track(buttons.GetElement(i));
                    if (ProcessAppButtonCached(btn, trayLeft, ref maxAppRight))
                    {
                        validButtonsCount++;
                    }
                    currentStage = "EnumerateButtons";
                }
            }
        }

        private Rectangle FindChevronButtonInternal(
            IUIAutomationElement root,
            IntPtr hTray,
            Stopwatch sw,
            ref string currentStage)
        {
            if (root == null) return Rectangle.Empty;

            CheckBudget(sw, "FindChevronBatch");
            var elem = root.FindFirstBuildCache(TreeScope.TreeScope_Descendants, _chevronCond, _chevronDiscoverCacheRequest);
            CheckBudget(sw, "FindChevronBatchCompleted");
            if (elem == null) return Rectangle.Empty;
            currentStage = "readChevron";
            tagRECT rect = elem.CachedBoundingRectangle;
            if (rect.right <= rect.left || rect.bottom <= rect.top)
            {
                if (Marshal.IsComObject(elem))
                {
                    try { Marshal.ReleaseComObject(elem); } catch { }
                }
                throw new InvalidOperationException("App button geometry unavailable");
            }
            InvalidateChevronCache();
            _cachedChevron = elem;
            _cachedTrayHwnd = hTray;
            return Rectangle.FromLTRB(rect.left, rect.top, rect.right, rect.bottom);
        }

        private IUIAutomationElement FindTaskbarFrameRepeaterInternal(
            IUIAutomationElement root,
            Stopwatch sw)
        {
            if (root == null) return null;

            CheckBudget(sw, "FindRepeaterQuery");
            var repeater = root.FindFirst(TreeScope.TreeScope_Descendants, _repeaterCond);
            CheckBudget(sw, "FindRepeaterQueryCompleted");
            if (repeater != null) return repeater;
            var frame = root.FindFirst(TreeScope.TreeScope_Descendants, _frameCond);
            CheckBudget(sw, "FindFrameQueryCompleted");
            return frame;
        }

        public static bool ProcessAppButtonCached(IUIAutomationElement elem, int trayLeft, ref int maxAppRight)
        {
            if (elem == null) return false;

            if (elem.CachedControlType != UIA_ButtonControlTypeId)
            {
                return false;
            }

            string autoId = elem.CachedAutomationId ?? "";
            string className = elem.CachedClassName ?? "";
            string name = elem.CachedName ?? "";

            if (autoId.IndexOf("SystemTray", StringComparison.OrdinalIgnoreCase) >= 0 ||
                autoId.IndexOf("NotifyItem", StringComparison.OrdinalIgnoreCase) >= 0 ||
                className.IndexOf("SystemTray", StringComparison.OrdinalIgnoreCase) >= 0 ||
                className.IndexOf("DropDown", StringComparison.OrdinalIgnoreCase) >= 0 ||
                className.IndexOf("Menu", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("隐藏的图标", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("Show hidden icons", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return false;
            }

            tagRECT rect = elem.CachedBoundingRectangle;
            int width = rect.right - rect.left;
            int height = rect.bottom - rect.top;
            if (width <= 0 || height <= 0)
            {
                throw new InvalidOperationException("App button geometry unavailable");
            }

            int r = rect.right;
            if (r > trayLeft)
            {
                // 契约：已在正确应用容器内的按钮右边跨 trayLeft 应当视已满（边界封顶 trayLeft）而非异常 Invalid
                r = trayLeft;
            }

            if (r > maxAppRight)
            {
                maxAppRight = r;
            }

            return true;
        }

        public void Dispose()
        {
            if (!_disposed)
            {
                _disposed = true;
                InvalidateChevronCache();
                InvalidateContainerCache();
                for (int i = _ownedComObjects.Count - 1; i >= 0; i--)
                {
                    object obj = _ownedComObjects[i];
                    if (obj != null && Marshal.IsComObject(obj))
                    {
                        try { Marshal.ReleaseComObject(obj); } catch { }
                    }
                }
                _ownedComObjects.Clear();
                _btnCond = null;
                _repeaterCond = null;
                _frameCond = null;
                _chevronCond = null;

                foreach (var cr in new[] { _chevronRefreshCacheRequest, _chevronDiscoverCacheRequest, _buttonCacheRequest })
                {
                    if (cr != null)
                    {
                        try { Marshal.ReleaseComObject(cr); } catch { }
                    }
                }
                _chevronRefreshCacheRequest = null;
                _chevronDiscoverCacheRequest = null;
                _buttonCacheRequest = null;

                if (_uia != null)
                {
                    try
                    {
                        Marshal.ReleaseComObject(_uia);
                    }
                    catch { }
                    _uia = null;
                }
            }
        }
    }
}
