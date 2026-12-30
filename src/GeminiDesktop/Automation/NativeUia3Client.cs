using System.Diagnostics;
using System.Runtime.InteropServices;
using GeminiDesktop.Models;
using GeminiDesktop.Native;

namespace GeminiDesktop.Automation;

/// <summary>
/// Zero-dependency native COM UI Automation 3 (CUIAutomation8 / IUIAutomation + IUIAutomation2)
/// client using verified Windows 10/11 SDK vtable offsets.
/// - Sets ConnectionTimeout / TransactionTimeout so hung windows never stall capture.
/// - Uses single-IPC FindAllBuildCache(TreeScope_Descendants) for native Windows apps (~10-40ms).
/// - Uses bounded UIA3 cached BFS for massive Chromium/Electron trees and shallow scans for remote canvases.
/// - Fetches rich states in the same cache call: HasKeyboardFocus, ToggleState, IsSelected,
///   ExpandCollapseState, Value, IsReadOnly, AutomationId, and ClickablePoint.
/// </summary>
public sealed unsafe class NativeUia3Client : IDisposable
{
    private static readonly Guid CLSID_CUIAutomation8 = new("e22ad333-b25f-460c-83d0-0581107395c9");
    private static readonly Guid CLSID_CUIAutomation = new("ff48dba4-60ef-4201-aa87-54103eef594e");
    private static readonly Guid IID_IUIAutomation = new("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee");
    private static readonly Guid IID_IUIAutomation2 = new("34723aff-0c9d-49d0-9896-7ab52df8cd8a");
    private static readonly Guid IID_IUIAutomationInvokePattern = new("fb377fbe-8ea6-46d5-9c73-6499642d3059");
    private static readonly Guid IID_IUIAutomationValuePattern = new("a94cd8b1-0844-4cd6-9d2d-640537ab39e9");
    private static readonly Guid IID_IUIAutomationTogglePattern = new("94cf8058-9b8d-4ab9-8bfd-4cd0a33c8c70");
    private static readonly Guid IID_IUIAutomationSelectionItemPattern = new("a8efa66a-0fda-421a-9194-38021f3578ea");
    private static readonly Guid IID_IUIAutomationExpandCollapsePattern = new("619be086-1f4e-4ee4-bafa-210128738730");

    // TreeScope flags
    private const int TreeScope_Element = 0x1;
    private const int TreeScope_Children = 0x2;
    private const int TreeScope_Descendants = 0x4;

    // AutomationElementMode
    private const int AutomationElementMode_None = 0;
    private const int AutomationElementMode_Full = 1;

    // Property IDs
    private const int UIA_RuntimeIdPropertyId = 30000;
    private const int UIA_BoundingRectanglePropertyId = 30001;
    private const int UIA_ControlTypePropertyId = 30003;
    private const int UIA_NamePropertyId = 30005;
    private const int UIA_HasKeyboardFocusPropertyId = 30008;
    private const int UIA_IsEnabledPropertyId = 30010;
    private const int UIA_AutomationIdPropertyId = 30011;
    private const int UIA_ClickablePointPropertyId = 30014;
    private const int UIA_IsPasswordPropertyId = 30019;
    private const int UIA_IsOffscreenPropertyId = 30022;
    private const int UIA_IsExpandCollapsePatternAvailablePropertyId = 30028;
    private const int UIA_IsSelectionItemPatternAvailablePropertyId = 30036;
    private const int UIA_IsTogglePatternAvailablePropertyId = 30041;
    private const int UIA_IsValuePatternAvailablePropertyId = 30043;
    private const int UIA_ValueValuePropertyId = 30045;
    private const int UIA_ValueIsReadOnlyPropertyId = 30046;
    private const int UIA_ExpandCollapseStatePropertyId = 30070;
    private const int UIA_SelectionItemIsSelectedPropertyId = 30079;
    private const int UIA_ToggleStatePropertyId = 30086;

    // Pattern IDs
    private const int UIA_InvokePatternId = 10000;
    private const int UIA_ValuePatternId = 10002;
    private const int UIA_ExpandCollapsePatternId = 10005;
    private const int UIA_SelectionItemPatternId = 10010;
    private const int UIA_TogglePatternId = 10015;

    // ControlType IDs
    private const int UIA_ButtonControlTypeId = 50000;
    private const int UIA_CheckBoxControlTypeId = 50002;
    private const int UIA_ComboBoxControlTypeId = 50003;
    private const int UIA_EditControlTypeId = 50004;
    private const int UIA_HyperlinkControlTypeId = 50005;
    private const int UIA_ImageControlTypeId = 50006;
    private const int UIA_ListItemControlTypeId = 50007;
    private const int UIA_MenuItemControlTypeId = 50011;
    private const int UIA_RadioButtonControlTypeId = 50013;
    private const int UIA_ScrollBarControlTypeId = 50014;
    private const int UIA_SliderControlTypeId = 50015;
    private const int UIA_SpinnerControlTypeId = 50016;
    private const int UIA_TabItemControlTypeId = 50019;
    private const int UIA_TextControlTypeId = 50020;
    private const int UIA_TreeItemControlTypeId = 50024;
    private const int UIA_ThumbControlTypeId = 50027;
    private const int UIA_DataItemControlTypeId = 50029;
    private const int UIA_DocumentControlTypeId = 50030;
    private const int UIA_SplitButtonControlTypeId = 50031;
    private const int UIA_SeparatorControlTypeId = 50038;

    private static readonly int[] InteractiveControlTypeIds =
    {
        UIA_ButtonControlTypeId,
        UIA_EditControlTypeId,
        UIA_DocumentControlTypeId,
        UIA_HyperlinkControlTypeId,
        UIA_MenuItemControlTypeId,
        UIA_TabItemControlTypeId,
        UIA_CheckBoxControlTypeId,
        UIA_RadioButtonControlTypeId,
        UIA_ComboBoxControlTypeId,
        UIA_ListItemControlTypeId,
        UIA_TreeItemControlTypeId,
        UIA_SplitButtonControlTypeId,
        UIA_SliderControlTypeId,
        UIA_DataItemControlTypeId,
        UIA_SpinnerControlTypeId
    };

    private static readonly HashSet<int> InteractiveSet = new(InteractiveControlTypeIds);

    private static readonly HashSet<int> LeafControlTypes = new()
    {
        UIA_ButtonControlTypeId,
        UIA_HyperlinkControlTypeId,
        UIA_CheckBoxControlTypeId,
        UIA_RadioButtonControlTypeId,
        UIA_SliderControlTypeId,
        UIA_ImageControlTypeId,
        UIA_TextControlTypeId,
        UIA_ScrollBarControlTypeId,
        UIA_SeparatorControlTypeId,
        UIA_ThumbControlTypeId
    };

    private static readonly HashSet<string> HugeDomProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "brave", "vivaldi", "opera", "arc", "firefox", "chromium",
        "code", "ms-teams", "teams", "slack", "discord", "obsidian", "notion", "spotify"
    };

    // VARIANT types
    private const ushort VT_I4 = 3;
    private const ushort VT_R8 = 5;
    private const ushort VT_BSTR = 8;
    private const ushort VT_BOOL = 11;
    private const ushort VT_ARRAY = 0x2000;

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct VARIANT
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public int intVal;
        [FieldOffset(8)] public short boolVal;
        [FieldOffset(8)] public double dblVal;
        [FieldOffset(8)] public IntPtr ptrVal;
    }

    [DllImport("oleaut32.dll")]
    private static extern int SafeArrayGetLBound(IntPtr psa, uint nDim, out int plLbound);

    [DllImport("oleaut32.dll")]
    private static extern int SafeArrayGetUBound(IntPtr psa, uint nDim, out int plUbound);

    [DllImport("oleaut32.dll")]
    private static extern int SafeArrayAccessData(IntPtr psa, out IntPtr ppvData);

    [DllImport("oleaut32.dll")]
    private static extern int SafeArrayUnaccessData(IntPtr psa);

    private IntPtr _uia;
    private IntPtr _flatCacheRequest;
    private IntPtr _bfsCacheRequest;
    private IntPtr _interactiveCondition;
    private bool _disposed;

    public bool IsAvailable => _uia != IntPtr.Zero && _flatCacheRequest != IntPtr.Zero && _bfsCacheRequest != IntPtr.Zero;

    public NativeUia3Client()
    {
        try
        {
            int hr = Win32.CoCreateInstance(CLSID_CUIAutomation8, IntPtr.Zero, Win32.CLSCTX_INPROC_SERVER, IID_IUIAutomation, out _uia);
            if (hr < 0 || _uia == IntPtr.Zero)
            {
                hr = Win32.CoCreateInstance(CLSID_CUIAutomation, IntPtr.Zero, Win32.CLSCTX_INPROC_SERVER, IID_IUIAutomation, out _uia);
            }

            if (hr < 0 || _uia == IntPtr.Zero)
            {
                _uia = IntPtr.Zero;
                return;
            }

            // Configure short RPC timeouts on IUIAutomation2 so frozen apps never stall captures
            if (ComQueryInterface(_uia, IID_IUIAutomation2, out IntPtr uia2) >= 0 && uia2 != IntPtr.Zero)
            {
                try
                {
                    Uia2PutConnectionTimeout(uia2, 220);
                    Uia2PutTransactionTimeout(uia2, 480);
                }
                finally
                {
                    ComRelease(ref uia2);
                }
            }

            _flatCacheRequest = BuildCacheRequest(TreeScope_Element, AutomationElementMode_None);
            _bfsCacheRequest = BuildCacheRequest(TreeScope_Element | TreeScope_Children, AutomationElementMode_Full);
            _interactiveCondition = BuildInteractiveCondition();
        }
        catch
        {
            Dispose();
        }
    }

    /// <summary>
    /// Collects visible, non-occluded interactive controls for a target window using UIA3.
    /// Native Windows apps use single-IPC FindAllBuildCache; massive Chromium/Electron trees
    /// use time-bounded UIA3 cached BFS so captures stay sub-100ms.
    /// </summary>
    public void CollectForWindow(
        IntPtr hwnd,
        string processName,
        bool isPopupWindow,
        Stopwatch sw,
        int timeoutMs,
        int maxElements,
        bool shallowOnly,
        int clipLeft,
        int clipTop,
        int clipRight,
        int clipBottom,
        double scaleX,
        double scaleY,
        IReadOnlyList<Win32.RECT> occluderRects,
        HashSet<(int, int)> seenCenters,
        List<UiElementInfo> output,
        ref int nextId)
    {
        if (!IsAvailable || hwnd == IntPtr.Zero || sw.ElapsedMilliseconds > timeoutMs || output.Count >= maxElements)
            return;

        if (UiaElementFromHandle(_uia, hwnd, out IntPtr root) < 0 || root == IntPtr.Zero)
            return;

        try
        {
            // Tracks center-bucket indices within THIS window only so higher Z-order windows are never
            // overwritten, while stacked same-window layers (modals/tabs/carousels) and nested inner controls win cleanly.
            var windowBuckets = new Dictionary<(int, int), int>();
            long winHandle = hwnd.ToInt64();

            bool useFlatSingleIpc = !shallowOnly &&
                                    _interactiveCondition != IntPtr.Zero &&
                                    (isPopupWindow || !HugeDomProcesses.Contains(processName));

            if (useFlatSingleIpc)
            {
                if (ElemFindAllBuildCache(root, TreeScope_Descendants, _interactiveCondition, _flatCacheRequest, out IntPtr arr) >= 0 &&
                    arr != IntPtr.Zero)
                {
                    try
                    {
                        if (ArrGetLength(arr, out int len) >= 0 && len > 0)
                        {
                            int limit = Math.Min(len, 240);
                            for (int i = 0; i < limit && output.Count < maxElements && sw.ElapsedMilliseconds <= timeoutMs; i++)
                            {
                                if (ArrGetElement(arr, i, out IntPtr elem) < 0 || elem == IntPtr.Zero)
                                    continue;
                                try
                                {
                                    TryAddCachedElement(
                                        elem, winHandle, clipLeft, clipTop, clipRight, clipBottom,
                                        scaleX, scaleY, occluderRects, seenCenters, windowBuckets, output, ref nextId);
                                }
                                finally
                                {
                                    ComRelease(ref elem);
                                }
                            }
                            return;
                        }
                    }
                    finally
                    {
                        ComRelease(ref arr);
                    }
                }
            }

            // Fast time-bounded UIA3 BFS (used for Chromium/Electron & shallow remote canvas scans)
            WalkBreadthFirstUia3(
                root, winHandle, sw, timeoutMs, maxElements,
                maxDepth: shallowOnly ? 3 : 12,
                maxContainers: shallowOnly ? 35 : 150,
                clipLeft, clipTop, clipRight, clipBottom,
                scaleX, scaleY, occluderRects, seenCenters, windowBuckets, output, ref nextId);
        }
        finally
        {
            ComRelease(ref root);
        }
    }

    /// <summary>
    /// Attempts direct native UIA3 Invoke / Toggle / SelectionItem / ExpandCollapse on the control at (screenX, screenY).
    /// Returns true if a native UIA3 pattern executed cleanly.
    /// </summary>
    public bool TryDirectInvokeAtPoint(int screenX, int screenY, out string patternUsed)
    {
        patternUsed = string.Empty;
        if (!IsAvailable) return false;

        var pt = new Win32.POINT { X = screenX, Y = screenY };
        if (UiaElementFromPoint(_uia, pt, out IntPtr elem) < 0 || elem == IntPtr.Zero)
            return false;

        try
        {
            int elemCt = 0;
            if (_flatCacheRequest != IntPtr.Zero &&
                ElemBuildUpdatedCache(elem, _flatCacheRequest, out IntPtr cached) >= 0 &&
                cached != IntPtr.Zero)
            {
                try
                {
                    if (ElemGetCachedControlType(cached, out int rCt) >= 0)
                        elemCt = rCt;
                }
                finally { ComRelease(ref cached); }
            }

            // Prefer TogglePattern on CheckBox / toggle controls so direct_uia toggles deterministically
            if (elemCt == UIA_CheckBoxControlTypeId &&
                ElemGetCurrentPatternAs(elem, UIA_TogglePatternId, IID_IUIAutomationTogglePattern, out IntPtr chkTog) >= 0 &&
                chkTog != IntPtr.Zero)
            {
                try
                {
                    if (TogglePatternToggle(chkTog) >= 0)
                    {
                        patternUsed = "Toggle";
                        return true;
                    }
                }
                finally { ComRelease(ref chkTog); }
            }

            if (ElemGetCurrentPatternAs(elem, UIA_InvokePatternId, IID_IUIAutomationInvokePattern, out IntPtr inv) >= 0 && inv != IntPtr.Zero)
            {
                try
                {
                    if (InvokePatternInvoke(inv) >= 0)
                    {
                        patternUsed = "Invoke";
                        return true;
                    }
                }
                finally { ComRelease(ref inv); }
            }

            if (ElemGetCurrentPatternAs(elem, UIA_TogglePatternId, IID_IUIAutomationTogglePattern, out IntPtr tog) >= 0 && tog != IntPtr.Zero)
            {
                try
                {
                    if (TogglePatternToggle(tog) >= 0)
                    {
                        patternUsed = "Toggle";
                        return true;
                    }
                }
                finally { ComRelease(ref tog); }
            }

            if (ElemGetCurrentPatternAs(elem, UIA_SelectionItemPatternId, IID_IUIAutomationSelectionItemPattern, out IntPtr sel) >= 0 && sel != IntPtr.Zero)
            {
                try
                {
                    if (SelPatternSelect(sel) >= 0)
                    {
                        patternUsed = "Select";
                        return true;
                    }
                }
                finally { ComRelease(ref sel); }
            }

            if (ElemGetCurrentPatternAs(elem, UIA_ExpandCollapsePatternId, IID_IUIAutomationExpandCollapsePattern, out IntPtr exp) >= 0 && exp != IntPtr.Zero)
            {
                try
                {
                    if (ExpPatternGetCurrentState(exp, out int state) >= 0)
                    {
                        int hr = state == 1 ? ExpPatternCollapse(exp) : ExpPatternExpand(exp);
                        if (hr >= 0)
                        {
                            patternUsed = state == 1 ? "Collapse" : "Expand";
                            return true;
                        }
                    }
                }
                finally { ComRelease(ref exp); }
            }
        }
        finally
        {
            ComRelease(ref elem);
        }

        return false;
    }

    /// <summary>
    /// Attempts direct native UIA3 ValuePattern.SetValue on an editable control at (screenX, screenY).
    /// </summary>
    public bool TryDirectSetValueAtPoint(int screenX, int screenY, string value)
    {
        if (!IsAvailable) return false;

        var pt = new Win32.POINT { X = screenX, Y = screenY };
        if (UiaElementFromPoint(_uia, pt, out IntPtr elem) < 0 || elem == IntPtr.Zero)
            return false;

        try
        {
            if (ElemGetCurrentPatternAs(elem, UIA_ValuePatternId, IID_IUIAutomationValuePattern, out IntPtr vp) >= 0 && vp != IntPtr.Zero)
            {
                IntPtr bstr = IntPtr.Zero;
                try
                {
                    if (ValuePatternGetCurrentIsReadOnly(vp, out int ro) >= 0 && ro != 0)
                        return false;
                    bstr = Marshal.StringToBSTR(value ?? string.Empty);
                    return ValuePatternSetValue(vp, bstr) >= 0;
                }
                finally
                {
                    if (bstr != IntPtr.Zero) Marshal.FreeBSTR(bstr);
                    ComRelease(ref vp);
                }
            }
        }
        finally
        {
            ComRelease(ref elem);
        }

        return false;
    }

    private void WalkBreadthFirstUia3(
        IntPtr root,
        long windowHandle,
        Stopwatch sw,
        int timeoutMs,
        int maxElements,
        int maxDepth,
        int maxContainers,
        int clipLeft,
        int clipTop,
        int clipRight,
        int clipBottom,
        double scaleX,
        double scaleY,
        IReadOnlyList<Win32.RECT> occluderRects,
        HashSet<(int, int)> seenCenters,
        Dictionary<(int, int), int> windowBuckets,
        List<UiElementInfo> output,
        ref int nextId)
    {
        var queue = new Queue<(IntPtr Node, int Depth)>();
        ComAddRef(root);
        queue.Enqueue((root, 0));

        int containersVisited = 0;

        try
        {
            while (queue.Count > 0 &&
                   output.Count < maxElements &&
                   containersVisited < maxContainers &&
                   sw.ElapsedMilliseconds <= timeoutMs)
            {
                var (node, depth) = queue.Dequeue();
                containersVisited++;

                IntPtr cachedParent = IntPtr.Zero;
                IntPtr childrenArr = IntPtr.Zero;
                try
                {
                    if (ElemBuildUpdatedCache(node, _bfsCacheRequest, out cachedParent) < 0 || cachedParent == IntPtr.Zero)
                        continue;

                    if (ElemGetCachedChildren(cachedParent, out childrenArr) < 0 || childrenArr == IntPtr.Zero)
                        continue;

                    if (ArrGetLength(childrenArr, out int count) < 0 || count <= 0)
                        continue;

                    int cap = Math.Min(count, 85);
                    for (int i = 0; i < cap && output.Count < maxElements && sw.ElapsedMilliseconds <= timeoutMs; i++)
                    {
                        if (ArrGetElement(childrenArr, i, out IntPtr child) < 0 || child == IntPtr.Zero)
                            continue;

                        bool enqueued = false;
                        try
                        {
                            if (ElemGetCachedIsOffscreen(child, out int isOff) >= 0 && isOff != 0)
                                continue;
                            if (ElemGetCachedIsEnabled(child, out int isEn) >= 0 && isEn == 0)
                                continue;

                            if (ElemGetCachedBoundingRectangle(child, out var rect) < 0)
                                continue;
                            if (rect.Width < 4 || rect.Height < 4 ||
                                rect.Right <= clipLeft || rect.Left >= clipRight ||
                                rect.Bottom <= clipTop || rect.Top >= clipBottom)
                                continue;

                            ElemGetCachedControlType(child, out int ct);

                            if (InteractiveSet.Contains(ct))
                            {
                                TryAddCachedElement(
                                    child, windowHandle, clipLeft, clipTop, clipRight, clipBottom,
                                    scaleX, scaleY, occluderRects, seenCenters, windowBuckets, output, ref nextId, preReadCt: ct, preReadRect: rect);
                            }

                            if (depth + 1 < maxDepth && !LeafControlTypes.Contains(ct))
                            {
                                queue.Enqueue((child, depth + 1));
                                enqueued = true;
                            }
                        }
                        finally
                        {
                            if (!enqueued)
                                ComRelease(ref child);
                        }
                    }
                }
                finally
                {
                    ComRelease(ref childrenArr);
                    ComRelease(ref cachedParent);
                    ComRelease(ref node);
                }
            }
        }
        finally
        {
            while (queue.Count > 0)
            {
                var (rem, _) = queue.Dequeue();
                ComRelease(ref rem);
            }
        }
    }

    private static void TryAddCachedElement(
        IntPtr elem,
        long windowHandle,
        int clipLeft,
        int clipTop,
        int clipRight,
        int clipBottom,
        double scaleX,
        double scaleY,
        IReadOnlyList<Win32.RECT> occluderRects,
        HashSet<(int, int)> seenCenters,
        Dictionary<(int, int), int> windowBuckets,
        List<UiElementInfo> output,
        ref int nextId,
        int? preReadCt = null,
        Win32.RECT? preReadRect = null)
    {
        if (!preReadRect.HasValue)
        {
            if (ElemGetCachedIsOffscreen(elem, out int isOff) >= 0 && isOff != 0) return;
            if (ElemGetCachedIsEnabled(elem, out int isEn) >= 0 && isEn == 0) return;
        }

        Win32.RECT rect;
        if (preReadRect.HasValue)
        {
            rect = preReadRect.Value;
        }
        else if (ElemGetCachedBoundingRectangle(elem, out rect) < 0)
        {
            return;
        }

        if (rect.Width < 6 || rect.Height < 6 ||
            rect.Right <= clipLeft || rect.Left >= clipRight ||
            rect.Bottom <= clipTop || rect.Top >= clipBottom)
            return;

        int ct = preReadCt ?? (ElemGetCachedControlType(elem, out int readCt) >= 0 ? readCt : 0);

        // Exclude full-monitor background panes, but NEVER exclude full-width editors/documents or horizontal toolbars!
        int clipW = clipRight - clipLeft;
        int clipH = clipBottom - clipTop;
        bool isFullScreenPane = rect.Width >= clipW * 0.96 && rect.Height >= clipH * 0.96;
        if (isFullScreenPane && ct != UIA_EditControlTypeId && ct != UIA_DocumentControlTypeId)
            return;

        int clampedL = Math.Clamp(rect.Left, clipLeft, clipRight - 1);
        int clampedT = Math.Clamp(rect.Top, clipTop, clipBottom - 1);
        int clampedR = Math.Clamp(rect.Right, clipLeft + 1, clipRight);
        int clampedB = Math.Clamp(rect.Bottom, clipTop + 1, clipBottom);
        int w = clampedR - clampedL;
        int h = clampedB - clampedT;
        if (w < 6 || h < 6) return;

        // Prefer cached ClickablePoint when available & inside clipped bounds, else center
        int clickX = clampedL + w / 2;
        int clickY = clampedT + h / 2;
        if (TryGetCachedClickablePoint(elem, out int cpX, out int cpY) &&
            cpX >= clampedL && cpX < clampedR && cpY >= clampedT && cpY < clampedB)
        {
            clickX = cpX;
            clickY = cpY;
        }

        // Z-order occlusion filter: skip ghost elements covered by higher Z-order windows
        if (IsOccludedByHigherWindow(clickX, clickY, occluderRects))
            return;

        string name = GetCachedBstr(elem, ElemGetCachedName).Trim();
        string autoIdRaw = GetCachedBstr(elem, ElemGetCachedAutomationId).Trim();
        string? autoId = string.IsNullOrEmpty(autoIdRaw) ? null : autoIdRaw;
        string? runtimeId = TryGetCachedRuntimeId(elem);
        bool isPassword = ElemGetCachedIsPassword(elem, out int pw) >= 0 && pw != 0;
        bool hasFocus = ElemGetCachedHasKeyboardFocus(elem, out int foc) >= 0 && foc != 0;

        bool hasValuePat = TryGetCachedBoolProp(elem, UIA_IsValuePatternAvailablePropertyId) == true;
        bool hasTogglePat = TryGetCachedBoolProp(elem, UIA_IsTogglePatternAvailablePropertyId) == true;
        bool hasSelItemPat = TryGetCachedBoolProp(elem, UIA_IsSelectionItemPatternAvailablePropertyId) == true;
        bool hasExpPat = TryGetCachedBoolProp(elem, UIA_IsExpandCollapsePatternAvailablePropertyId) == true;

        string? val = isPassword
            ? "[password]"
            : (hasValuePat ? TryGetCachedStringProp(elem, UIA_ValueValuePropertyId) : null);

        bool isEditableControl = ct is UIA_EditControlTypeId or UIA_DocumentControlTypeId or UIA_ComboBoxControlTypeId or UIA_SpinnerControlTypeId;
        bool isReadOnly = hasValuePat && isEditableControl && TryGetCachedBoolProp(elem, UIA_ValueIsReadOnlyPropertyId) == true;

        string? toggleState = hasTogglePat
            ? TryGetCachedIntProp(elem, UIA_ToggleStatePropertyId) switch
            {
                0 => "unchecked",
                1 => "checked",
                2 => "indeterminate",
                _ => null
            }
            : null;

        bool? isSelected = hasSelItemPat ? TryGetCachedBoolProp(elem, UIA_SelectionItemIsSelectedPropertyId) : null;

        string? expandState = hasExpPat
            ? TryGetCachedIntProp(elem, UIA_ExpandCollapseStatePropertyId) switch
            {
                0 => "collapsed",
                1 => "expanded",
                2 => "partially_expanded",
                _ => null
            }
            : null;

        bool worthKeeping = !string.IsNullOrEmpty(name) ||
                            !string.IsNullOrEmpty(val) ||
                            !string.IsNullOrEmpty(autoId) ||
                            ct == UIA_EditControlTypeId ||
                            ct == UIA_DocumentControlTypeId ||
                            ct == UIA_ComboBoxControlTypeId ||
                            ct == UIA_CheckBoxControlTypeId ||
                            ct == UIA_SliderControlTypeId;

        if (!worthKeeping) return;

        // Tighter 6px dedup bucket so neighboring small toolbar buttons don't collide.
        // On a collision within the SAME window, let later paint-order stacked siblings (modals,
        // active tabs, stacked cards) or strictly smaller nested inner controls replace the outer/buried entry.
        string controlTypeName = ControlTypeName(ct);
        var bucket = (clickX / 6, clickY / 6);
        int replaceIndex = -1;
        if (!seenCenters.Add(bucket))
        {
            if (!windowBuckets.TryGetValue(bucket, out int existingIdx))
                return; // Protected by a higher Z-order window/popup

            var prev = output[existingIdx];
            bool sameSizedStack = prev.ControlType == controlTypeName &&
                                  Math.Abs(prev.ScreenW - w) <= 24 &&
                                  Math.Abs(prev.ScreenH - h) <= 24;
            bool smallerNestedControl = (long)w * h < (long)prev.ScreenW * prev.ScreenH * 3 / 4;

            if (!sameSizedStack && !smallerNestedControl)
                return;

            replaceIndex = existingIdx;
        }

        int imgX = (int)Math.Round((clampedL - clipLeft) / scaleX);
        int imgY = (int)Math.Round((clampedT - clipTop) / scaleY);
        int imgW = Math.Max(1, (int)Math.Round(w / scaleX));
        int imgH = Math.Max(1, (int)Math.Round(h / scaleY));
        int clickImgX = (int)Math.Round((clickX - clipLeft) / scaleX);
        int clickImgY = (int)Math.Round((clickY - clipTop) / scaleY);

        var info = new UiElementInfo
        {
            Id = replaceIndex >= 0 ? output[replaceIndex].Id : nextId++,
            WindowHandle = windowHandle,
            RuntimeId = runtimeId,
            ControlType = controlTypeName,
            Name = name.Length > 80 ? name[..80] + "…" : name,
            Value = val != null && val.Length > 80 ? val[..80] + "…" : val,
            AutomationId = autoId != null && autoId.Length > 48 ? autoId[..48] : autoId,
            Source = "uia",
            HasFocus = hasFocus,
            IsReadOnly = isReadOnly,
            ToggleState = toggleState,
            IsSelected = isSelected,
            ExpandState = expandState,
            ImageX = imgX,
            ImageY = imgY,
            ImageW = imgW,
            ImageH = imgH,
            CenterImageX = clickImgX,
            CenterImageY = clickImgY,
            ScreenX = clampedL,
            ScreenY = clampedT,
            ScreenW = w,
            ScreenH = h,
            ClickScreenX = clickX,
            ClickScreenY = clickY
        };

        if (replaceIndex >= 0)
        {
            output[replaceIndex] = info;
        }
        else
        {
            windowBuckets[bucket] = output.Count;
            output.Add(info);
        }
    }

    private static bool IsOccludedByHigherWindow(int x, int y, IReadOnlyList<Win32.RECT> occluders)
    {
        for (int i = 0; i < occluders.Count; i++)
        {
            var r = occluders[i];
            if (x >= r.Left && x < r.Right && y >= r.Top && y < r.Bottom)
                return true;
        }
        return false;
    }

    private IntPtr BuildCacheRequest(int treeScope, int elementMode)
    {
        if (UiaCreateCacheRequest(_uia, out IntPtr req) < 0 || req == IntPtr.Zero)
            return IntPtr.Zero;

        CacheReqPutTreeScope(req, treeScope);
        CacheReqPutElementMode(req, elementMode);

        if (UiaGetControlViewCondition(_uia, out IntPtr ctrlCond) >= 0 && ctrlCond != IntPtr.Zero)
        {
            CacheReqPutTreeFilter(req, ctrlCond);
            ComRelease(ref ctrlCond);
        }

        int[] props =
        {
            UIA_RuntimeIdPropertyId,
            UIA_IsOffscreenPropertyId,
            UIA_IsEnabledPropertyId,
            UIA_BoundingRectanglePropertyId,
            UIA_ControlTypePropertyId,
            UIA_NamePropertyId,
            UIA_AutomationIdPropertyId,
            UIA_IsPasswordPropertyId,
            UIA_HasKeyboardFocusPropertyId,
            UIA_ClickablePointPropertyId,
            UIA_IsExpandCollapsePatternAvailablePropertyId,
            UIA_IsSelectionItemPatternAvailablePropertyId,
            UIA_IsTogglePatternAvailablePropertyId,
            UIA_IsValuePatternAvailablePropertyId,
            UIA_ValueValuePropertyId,
            UIA_ValueIsReadOnlyPropertyId,
            UIA_ToggleStatePropertyId,
            UIA_SelectionItemIsSelectedPropertyId,
            UIA_ExpandCollapseStatePropertyId
        };

        foreach (int p in props)
            CacheReqAddProperty(req, p);

        return req;
    }

    private IntPtr BuildInteractiveCondition()
    {
        var typeConds = new IntPtr[InteractiveControlTypeIds.Length];
        IntPtr orCond = IntPtr.Zero;
        IntPtr enabledCond = IntPtr.Zero;
        IntPtr onScreenCond = IntPtr.Zero;
        IntPtr and1 = IntPtr.Zero;
        IntPtr finalCond = IntPtr.Zero;

        try
        {
            for (int i = 0; i < InteractiveControlTypeIds.Length; i++)
            {
                var v = new VARIANT { vt = VT_I4, intVal = InteractiveControlTypeIds[i] };
                if (UiaCreatePropertyCondition(_uia, UIA_ControlTypePropertyId, v, out typeConds[i]) < 0)
                    return IntPtr.Zero;
            }

            fixed (IntPtr* ptr = typeConds)
            {
                if (UiaCreateOrConditionFromNativeArray(_uia, ptr, typeConds.Length, out orCond) < 0 || orCond == IntPtr.Zero)
                    return IntPtr.Zero;
            }

            var vTrue = new VARIANT { vt = VT_BOOL, boolVal = -1 };
            var vFalse = new VARIANT { vt = VT_BOOL, boolVal = 0 };

            if (UiaCreatePropertyCondition(_uia, UIA_IsEnabledPropertyId, vTrue, out enabledCond) < 0 ||
                UiaCreatePropertyCondition(_uia, UIA_IsOffscreenPropertyId, vFalse, out onScreenCond) < 0)
            {
                // Return type-only OR condition if secondary condition fails
                IntPtr fallback = orCond;
                orCond = IntPtr.Zero;
                return fallback;
            }

            if (UiaCreateAndCondition(_uia, orCond, enabledCond, out and1) < 0 || and1 == IntPtr.Zero)
                return IntPtr.Zero;

            if (UiaCreateAndCondition(_uia, and1, onScreenCond, out finalCond) < 0 || finalCond == IntPtr.Zero)
                return IntPtr.Zero;

            return finalCond;
        }
        finally
        {
            for (int i = 0; i < typeConds.Length; i++) ComRelease(ref typeConds[i]);
            ComRelease(ref orCond);
            ComRelease(ref enabledCond);
            ComRelease(ref onScreenCond);
            ComRelease(ref and1);
        }
    }

    private static string GetCachedBstr(IntPtr elem, Func<IntPtr, IntPtr> getter)
    {
        IntPtr bstr = getter(elem);
        if (bstr == IntPtr.Zero) return string.Empty;
        try
        {
            return Marshal.PtrToStringBSTR(bstr) ?? string.Empty;
        }
        finally
        {
            Win32.SysFreeString(bstr);
        }
    }

    private static string? TryGetCachedStringProp(IntPtr elem, int propId)
    {
        VARIANT v = default;
        try
        {
            if (ElemGetCachedPropertyValue(elem, propId, out v) < 0) return null;
            if (v.vt == VT_BSTR && v.ptrVal != IntPtr.Zero)
            {
                string s = (Marshal.PtrToStringBSTR(v.ptrVal) ?? string.Empty).Trim();
                return string.IsNullOrEmpty(s) ? null : s;
            }
            return null;
        }
        finally
        {
            Win32.VariantClear((IntPtr)(&v));
        }
    }

    private static bool? TryGetCachedBoolProp(IntPtr elem, int propId)
    {
        VARIANT v = default;
        try
        {
            if (ElemGetCachedPropertyValue(elem, propId, out v) < 0) return null;
            if (v.vt == VT_BOOL) return v.boolVal != 0;
            return null;
        }
        finally
        {
            Win32.VariantClear((IntPtr)(&v));
        }
    }

    private static int? TryGetCachedIntProp(IntPtr elem, int propId)
    {
        VARIANT v = default;
        try
        {
            if (ElemGetCachedPropertyValue(elem, propId, out v) < 0) return null;
            if (v.vt == VT_I4) return v.intVal;
            return null;
        }
        finally
        {
            Win32.VariantClear((IntPtr)(&v));
        }
    }

    private static string? TryGetCachedRuntimeId(IntPtr elem)
    {
        VARIANT v = default;
        try
        {
            if (ElemGetCachedPropertyValue(elem, UIA_RuntimeIdPropertyId, out v) < 0)
                return null;

            if (v.vt == (VT_ARRAY | VT_I4) && v.ptrVal != IntPtr.Zero)
            {
                if (SafeArrayGetLBound(v.ptrVal, 1, out int lb) >= 0 &&
                    SafeArrayGetUBound(v.ptrVal, 1, out int ub) >= 0 &&
                    ub >= lb &&
                    SafeArrayAccessData(v.ptrVal, out IntPtr dataPtr) >= 0)
                {
                    try
                    {
                        int count = Math.Min(ub - lb + 1, 32);
                        int* ints = (int*)dataPtr;
                        if (count <= 0) return null;
                        var parts = new int[count];
                        for (int i = 0; i < count; i++)
                            parts[i] = ints[i];
                        return string.Join(".", parts);
                    }
                    finally
                    {
                        SafeArrayUnaccessData(v.ptrVal);
                    }
                }
            }
            return null;
        }
        finally
        {
            Win32.VariantClear((IntPtr)(&v));
        }
    }

    private static bool TryGetCachedClickablePoint(IntPtr elem, out int x, out int y)
    {
        x = 0;
        y = 0;
        VARIANT v = default;
        try
        {
            if (ElemGetCachedPropertyValue(elem, UIA_ClickablePointPropertyId, out v) < 0)
                return false;

            if (v.vt == (VT_ARRAY | VT_R8) && v.ptrVal != IntPtr.Zero)
            {
                if (SafeArrayGetLBound(v.ptrVal, 1, out int lb) >= 0 &&
                    SafeArrayGetUBound(v.ptrVal, 1, out int ub) >= 0 &&
                    ub - lb + 1 >= 2 &&
                    SafeArrayAccessData(v.ptrVal, out IntPtr dataPtr) >= 0)
                {
                    try
                    {
                        double* coords = (double*)dataPtr;
                        if (double.IsFinite(coords[0]) && double.IsFinite(coords[1]))
                        {
                            x = (int)Math.Round(coords[0]);
                            y = (int)Math.Round(coords[1]);
                            return true;
                        }
                    }
                    finally
                    {
                        SafeArrayUnaccessData(v.ptrVal);
                    }
                }
            }
            return false;
        }
        finally
        {
            Win32.VariantClear((IntPtr)(&v));
        }
    }

    private static string ControlTypeName(int ct) => ct switch
    {
        UIA_ButtonControlTypeId => "Button",
        UIA_CheckBoxControlTypeId => "CheckBox",
        UIA_ComboBoxControlTypeId => "ComboBox",
        UIA_EditControlTypeId => "Edit",
        UIA_HyperlinkControlTypeId => "Hyperlink",
        UIA_ListItemControlTypeId => "ListItem",
        UIA_MenuItemControlTypeId => "MenuItem",
        UIA_RadioButtonControlTypeId => "RadioButton",
        UIA_SliderControlTypeId => "Slider",
        UIA_SpinnerControlTypeId => "Spinner",
        UIA_TabItemControlTypeId => "TabItem",
        UIA_TreeItemControlTypeId => "TreeItem",
        UIA_DataItemControlTypeId => "DataItem",
        UIA_DocumentControlTypeId => "Document",
        UIA_SplitButtonControlTypeId => "SplitButton",
        _ => "Control"
    };

    // Verified COM vtable delegates (Windows SDK 10.0.26100.0 UIAutomationClient.h)
    private static int ComQueryInterface(IntPtr punk, in Guid iid, out IntPtr ppv)
    {
        void** vtbl = *(void***)punk;
        fixed (Guid* pIid = &iid)
        fixed (IntPtr* pOut = &ppv)
            return ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)vtbl[0])(punk, pIid, pOut);
    }

    private static void ComAddRef(IntPtr punk)
    {
        if (punk == IntPtr.Zero) return;
        void** vtbl = *(void***)punk;
        _ = ((delegate* unmanaged[Stdcall]<IntPtr, uint>)vtbl[1])(punk);
    }

    private static void ComRelease(ref IntPtr punk)
    {
        if (punk == IntPtr.Zero) return;
        IntPtr p = punk;
        punk = IntPtr.Zero;
        void** vtbl = *(void***)p;
        _ = ((delegate* unmanaged[Stdcall]<IntPtr, uint>)vtbl[2])(p);
    }

    // IUIAutomation
    private static int UiaElementFromHandle(IntPtr uia, IntPtr hwnd, out IntPtr elem)
    {
        void** vtbl = *(void***)uia;
        fixed (IntPtr* pOut = &elem)
            return ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)vtbl[6])(uia, hwnd, pOut);
    }

    private static int UiaElementFromPoint(IntPtr uia, Win32.POINT pt, out IntPtr elem)
    {
        void** vtbl = *(void***)uia;
        fixed (IntPtr* pOut = &elem)
            return ((delegate* unmanaged[Stdcall]<IntPtr, Win32.POINT, IntPtr*, int>)vtbl[7])(uia, pt, pOut);
    }

    private static int UiaGetControlViewCondition(IntPtr uia, out IntPtr cond)
    {
        void** vtbl = *(void***)uia;
        fixed (IntPtr* pOut = &cond)
            return ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)vtbl[18])(uia, pOut);
    }

    private static int UiaCreateCacheRequest(IntPtr uia, out IntPtr req)
    {
        void** vtbl = *(void***)uia;
        fixed (IntPtr* pOut = &req)
            return ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)vtbl[20])(uia, pOut);
    }

    private static int UiaCreatePropertyCondition(IntPtr uia, int propId, VARIANT val, out IntPtr cond)
    {
        void** vtbl = *(void***)uia;
        fixed (IntPtr* pOut = &cond)
            return ((delegate* unmanaged[Stdcall]<IntPtr, int, VARIANT, IntPtr*, int>)vtbl[23])(uia, propId, val, pOut);
    }

    private static int UiaCreateAndCondition(IntPtr uia, IntPtr c1, IntPtr c2, out IntPtr cond)
    {
        void** vtbl = *(void***)uia;
        fixed (IntPtr* pOut = &cond)
            return ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, IntPtr*, int>)vtbl[25])(uia, c1, c2, pOut);
    }

    private static int UiaCreateOrConditionFromNativeArray(IntPtr uia, IntPtr* conds, int count, out IntPtr cond)
    {
        void** vtbl = *(void***)uia;
        fixed (IntPtr* pOut = &cond)
            return ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int, IntPtr*, int>)vtbl[30])(uia, conds, count, pOut);
    }

    // IUIAutomation2
    private static int Uia2PutConnectionTimeout(IntPtr uia2, uint ms)
    {
        void** vtbl = *(void***)uia2;
        return ((delegate* unmanaged[Stdcall]<IntPtr, uint, int>)vtbl[61])(uia2, ms);
    }

    private static int Uia2PutTransactionTimeout(IntPtr uia2, uint ms)
    {
        void** vtbl = *(void***)uia2;
        return ((delegate* unmanaged[Stdcall]<IntPtr, uint, int>)vtbl[63])(uia2, ms);
    }

    // IUIAutomationCacheRequest
    private static int CacheReqAddProperty(IntPtr req, int propId)
    {
        void** vtbl = *(void***)req;
        return ((delegate* unmanaged[Stdcall]<IntPtr, int, int>)vtbl[3])(req, propId);
    }

    private static int CacheReqPutTreeScope(IntPtr req, int scope)
    {
        void** vtbl = *(void***)req;
        return ((delegate* unmanaged[Stdcall]<IntPtr, int, int>)vtbl[7])(req, scope);
    }

    private static int CacheReqPutTreeFilter(IntPtr req, IntPtr cond)
    {
        void** vtbl = *(void***)req;
        return ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)vtbl[9])(req, cond);
    }

    private static int CacheReqPutElementMode(IntPtr req, int mode)
    {
        void** vtbl = *(void***)req;
        return ((delegate* unmanaged[Stdcall]<IntPtr, int, int>)vtbl[11])(req, mode);
    }

    // IUIAutomationElement
    private static int ElemFindAllBuildCache(IntPtr elem, int scope, IntPtr cond, IntPtr cacheReq, out IntPtr arr)
    {
        void** vtbl = *(void***)elem;
        fixed (IntPtr* pOut = &arr)
            return ((delegate* unmanaged[Stdcall]<IntPtr, int, IntPtr, IntPtr, IntPtr*, int>)vtbl[8])(elem, scope, cond, cacheReq, pOut);
    }

    private static int ElemBuildUpdatedCache(IntPtr elem, IntPtr cacheReq, out IntPtr updated)
    {
        void** vtbl = *(void***)elem;
        fixed (IntPtr* pOut = &updated)
            return ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)vtbl[9])(elem, cacheReq, pOut);
    }

    private static int ElemGetCachedPropertyValue(IntPtr elem, int propId, out VARIANT retVal)
    {
        void** vtbl = *(void***)elem;
        fixed (VARIANT* pOut = &retVal)
            return ((delegate* unmanaged[Stdcall]<IntPtr, int, VARIANT*, int>)vtbl[12])(elem, propId, pOut);
    }

    private static int ElemGetCurrentPatternAs(IntPtr elem, int patternId, in Guid riid, out IntPtr pat)
    {
        void** vtbl = *(void***)elem;
        fixed (Guid* pIid = &riid)
        fixed (IntPtr* pOut = &pat)
            return ((delegate* unmanaged[Stdcall]<IntPtr, int, Guid*, IntPtr*, int>)vtbl[14])(elem, patternId, pIid, pOut);
    }

    private static int ElemGetCachedChildren(IntPtr elem, out IntPtr children)
    {
        void** vtbl = *(void***)elem;
        fixed (IntPtr* pOut = &children)
            return ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)vtbl[19])(elem, pOut);
    }

    private static int ElemGetCachedControlType(IntPtr elem, out int ct)
    {
        void** vtbl = *(void***)elem;
        fixed (int* pOut = &ct)
            return ((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)vtbl[53])(elem, pOut);
    }

    private static IntPtr ElemGetCachedName(IntPtr elem)
    {
        void** vtbl = *(void***)elem;
        IntPtr bstr = IntPtr.Zero;
        _ = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)vtbl[55])(elem, &bstr);
        return bstr;
    }

    private static int ElemGetCachedHasKeyboardFocus(IntPtr elem, out int focused)
    {
        void** vtbl = *(void***)elem;
        fixed (int* pOut = &focused)
            return ((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)vtbl[58])(elem, pOut);
    }

    private static int ElemGetCachedIsEnabled(IntPtr elem, out int enabled)
    {
        void** vtbl = *(void***)elem;
        fixed (int* pOut = &enabled)
            return ((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)vtbl[60])(elem, pOut);
    }

    private static IntPtr ElemGetCachedAutomationId(IntPtr elem)
    {
        void** vtbl = *(void***)elem;
        IntPtr bstr = IntPtr.Zero;
        _ = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)vtbl[61])(elem, &bstr);
        return bstr;
    }

    private static int ElemGetCachedIsPassword(IntPtr elem, out int isPw)
    {
        void** vtbl = *(void***)elem;
        fixed (int* pOut = &isPw)
            return ((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)vtbl[67])(elem, pOut);
    }

    private static int ElemGetCachedIsOffscreen(IntPtr elem, out int isOff)
    {
        void** vtbl = *(void***)elem;
        fixed (int* pOut = &isOff)
            return ((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)vtbl[70])(elem, pOut);
    }

    private static int ElemGetCachedBoundingRectangle(IntPtr elem, out Win32.RECT rect)
    {
        void** vtbl = *(void***)elem;
        fixed (Win32.RECT* pOut = &rect)
            return ((delegate* unmanaged[Stdcall]<IntPtr, Win32.RECT*, int>)vtbl[75])(elem, pOut);
    }

    // IUIAutomationElementArray
    private static int ArrGetLength(IntPtr arr, out int len)
    {
        void** vtbl = *(void***)arr;
        fixed (int* pOut = &len)
            return ((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)vtbl[3])(arr, pOut);
    }

    private static int ArrGetElement(IntPtr arr, int idx, out IntPtr elem)
    {
        void** vtbl = *(void***)arr;
        fixed (IntPtr* pOut = &elem)
            return ((delegate* unmanaged[Stdcall]<IntPtr, int, IntPtr*, int>)vtbl[4])(arr, idx, pOut);
    }

    // Patterns
    private static int InvokePatternInvoke(IntPtr inv)
    {
        void** vtbl = *(void***)inv;
        return ((delegate* unmanaged[Stdcall]<IntPtr, int>)vtbl[3])(inv);
    }

    private static int ValuePatternSetValue(IntPtr vp, IntPtr bstr)
    {
        void** vtbl = *(void***)vp;
        return ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)vtbl[3])(vp, bstr);
    }

    private static int ValuePatternGetCurrentIsReadOnly(IntPtr vp, out int ro)
    {
        void** vtbl = *(void***)vp;
        fixed (int* pOut = &ro)
            return ((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)vtbl[5])(vp, pOut);
    }

    private static int TogglePatternToggle(IntPtr tog)
    {
        void** vtbl = *(void***)tog;
        return ((delegate* unmanaged[Stdcall]<IntPtr, int>)vtbl[3])(tog);
    }

    private static int SelPatternSelect(IntPtr sel)
    {
        void** vtbl = *(void***)sel;
        return ((delegate* unmanaged[Stdcall]<IntPtr, int>)vtbl[3])(sel);
    }

    private static int ExpPatternExpand(IntPtr exp)
    {
        void** vtbl = *(void***)exp;
        return ((delegate* unmanaged[Stdcall]<IntPtr, int>)vtbl[3])(exp);
    }

    private static int ExpPatternCollapse(IntPtr exp)
    {
        void** vtbl = *(void***)exp;
        return ((delegate* unmanaged[Stdcall]<IntPtr, int>)vtbl[4])(exp);
    }

    private static int ExpPatternGetCurrentState(IntPtr exp, out int state)
    {
        void** vtbl = *(void***)exp;
        fixed (int* pOut = &state)
            return ((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)vtbl[5])(exp, pOut);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ComRelease(ref _interactiveCondition);
        ComRelease(ref _bfsCacheRequest);
        ComRelease(ref _flatCacheRequest);
        ComRelease(ref _uia);
    }
}
