using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using VoiceMore.Core.Context;
using VoiceMore.Platform.Interop;

namespace VoiceMore.Platform.Context;

/// <summary>
/// Deterministic raw COM pointer guard that releases its <c>IUnknown</c> reference exactly once
/// via vtable slot 2 (<c>IUnknown::Release</c>) on the calling thread, avoiding RCW finalizer leaks.
/// </summary>
internal unsafe struct ComPtr : IDisposable
{
    private nint _ptr;

    public ComPtr(nint ptr)
    {
        _ptr = ptr;
    }

    public readonly bool IsNull => _ptr == 0;

    public readonly nint Pointer => _ptr;

    public nint Detach() => Interlocked.Exchange(ref _ptr, 0);

    public void Dispose()
    {
        nint p = Interlocked.Exchange(ref _ptr, 0);
        if (p != 0)
        {
            void** vtbl = *(void***)p;
            _ = ((delegate* unmanaged[Stdcall]<nint, uint>)vtbl[2])(p);
        }
    }
}

/// <summary>
/// Raw COM vtable bindings for Windows UI Automation (<c>UIAutomationClient.h</c>, Windows SDK 10.0.26100.0)
/// plus internal Win32 helpers for UWP unwrapping, token elevation, DWM cloaking, and classic Edit fallback.
/// </summary>
internal static unsafe partial class UiaComInterop
{
    // Verified CLSIDs & IIDs from Windows SDK 10.0.26100.0 UIAutomationClient.h
    public static readonly Guid CLSID_CUIAutomation = new("ff48dba4-60ef-4201-aa87-54103eef594e");
    public static readonly Guid CLSID_CUIAutomation8 = new("e22ad333-b25f-460c-83d0-0581107395c9");
    public static readonly Guid IID_IUIAutomation = new("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee");
    public static readonly Guid IID_IUIAutomation2 = new("34723aff-0c9d-49d0-9896-7ab52df8cd8a");
    public static readonly Guid IID_IUIAutomationElement = new("d22108aa-8ac5-49a5-837b-37bbb3d7591e");
    public static readonly Guid IID_IUIAutomationValuePattern = new("a94cd8b1-0844-4cd6-9d2d-640537ab39e9");
    public static readonly Guid IID_IUIAutomationTextPattern = new("32eba289-3583-42c9-9c59-3b6d9a1e9b6a");
    public static readonly Guid IID_IUIAutomationTextPattern2 = new("506a921a-fcc9-409f-b23b-37eb74106872");

    // UIA Pattern, Property & Enum IDs (UIAutomationClient.h / UIAutomationCore.h)
    public const int UIA_ValuePatternId = 10002;
    public const int UIA_TextPatternId = 10014;
    public const int UIA_TextPattern2Id = 10024;
    public const int UIA_IsPasswordPropertyId = 30019;

    public const int UIA_MenuControlTypeId = 50009;
    public const int UIA_ToolTipControlTypeId = 50022;

    public const int TextUnit_Character = 0;
    public const int TextPatternRangeEndpoint_Start = 0;
    public const int TextPatternRangeEndpoint_End = 1;

    // Win32 constants not already declared in Win32Native
    public const uint GW_OWNER = 4u;
    public const uint WS_CAPTION = 0x00C00000u;
    public const uint WS_EX_APPWINDOW = 0x00040000u;
    public const uint ES_PASSWORD = 0x0020u;
    public const uint WM_GETTEXT = 0x000Du;
    public const uint WM_GETTEXTLENGTH = 0x000Eu;
    public const uint EM_GETSEL = 0x00B0u;
    public const uint SMTO_ABORTIFHUNG = 0x0002u;
    public const uint DWMWA_CLOAKED = 14u;

    public const uint DefaultUiaTimeoutMs = 150u;
    public const int MaxSelectionChars = 4_000;
    public const int MaxObserverDocumentChars = 20_000;
    public const int ObserverTrailingSliceChars = 4_000;

    #region Additional Context-Local Win32 & OLEAut32 P/Invokes

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool EnumChildWindows(nint hWndParent, Win32Native.EnumWindowsProc lpEnumFunc, nint lParam);

    [LibraryImport("user32.dll", SetLastError = true)]
    public static partial nint GetWindow(nint hWnd, uint uCmd);

    [LibraryImport("user32.dll", SetLastError = true)]
    public static partial nint SendMessageTimeoutW(
        nint hWnd,
        uint msg,
        nuint wParam,
        nint lParam,
        uint fuFlags,
        uint uTimeout,
        out nuint lpdwResult);

    [LibraryImport("dwmapi.dll")]
    public static partial int DwmGetWindowAttribute(
        nint hwnd,
        uint dwAttribute,
        out int pvAttribute,
        uint cbAttribute);

    [LibraryImport("oleaut32.dll")]
    public static partial void SysFreeString(nint bstrString);

    [LibraryImport("oleaut32.dll")]
    public static partial int SafeArrayDestroy(nint psa);

    [LibraryImport("oleaut32.dll")]
    public static partial int SafeArrayGetLBound(nint psa, uint nDim, out int plLbound);

    [LibraryImport("oleaut32.dll")]
    public static partial int SafeArrayGetUBound(nint psa, uint nDim, out int plUbound);

    [LibraryImport("oleaut32.dll")]
    public static partial int SafeArrayAccessData(nint psa, out nint ppvData);

    [LibraryImport("oleaut32.dll")]
    public static partial int SafeArrayUnaccessData(nint psa);

    #endregion

    #region IUIAutomation / IUIAutomation2 Vtable Invokers

    // IUIAutomation slot 3: CompareElements
    public static bool CompareElements(nint uia, nint el1, nint el2)
    {
        if (uia == 0 || el1 == 0 || el2 == 0)
        {
            return false;
        }

        void** vtbl = *(void***)uia;
        int areSame = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, nint, nint, int*, int>)vtbl[3])(uia, el1, el2, &areSame);
        return hr >= 0 && areSame != 0;
    }

    // IUIAutomation slot 6: ElementFromHandle
    public static ComPtr ElementFromHandle(nint uia, nint hwnd)
    {
        if (uia == 0 || hwnd == 0)
        {
            return default;
        }

        void** vtbl = *(void***)uia;
        nint element = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)vtbl[6])(uia, hwnd, &element);
        return hr >= 0 ? new ComPtr(element) : default;
    }

    // IUIAutomation slot 8: GetFocusedElement
    public static ComPtr GetFocusedElement(nint uia)
    {
        if (uia == 0)
        {
            return default;
        }

        void** vtbl = *(void***)uia;
        nint element = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, nint*, int>)vtbl[8])(uia, &element);
        return hr >= 0 ? new ComPtr(element) : default;
    }

    // IUIAutomation2 slot 60/61: get/put_ConnectionTimeout
    public static bool TrySetConnectionTimeout(nint uia2, uint timeoutMs)
    {
        if (uia2 == 0)
        {
            return false;
        }

        void** vtbl = *(void***)uia2;
        int hr = ((delegate* unmanaged[Stdcall]<nint, uint, int>)vtbl[61])(uia2, timeoutMs);
        return hr >= 0;
    }

    public static bool TryGetConnectionTimeout(nint uia2, out uint timeoutMs)
    {
        timeoutMs = 0;
        if (uia2 == 0)
        {
            return false;
        }

        void** vtbl = *(void***)uia2;
        uint value = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, uint*, int>)vtbl[60])(uia2, &value);
        if (hr >= 0)
        {
            timeoutMs = value;
            return true;
        }

        return false;
    }

    // IUIAutomation2 slot 62/63: get/put_TransactionTimeout
    public static bool TrySetTransactionTimeout(nint uia2, uint timeoutMs)
    {
        if (uia2 == 0)
        {
            return false;
        }

        void** vtbl = *(void***)uia2;
        int hr = ((delegate* unmanaged[Stdcall]<nint, uint, int>)vtbl[63])(uia2, timeoutMs);
        return hr >= 0;
    }

    public static bool TryGetTransactionTimeout(nint uia2, out uint timeoutMs)
    {
        timeoutMs = 0;
        if (uia2 == 0)
        {
            return false;
        }

        void** vtbl = *(void***)uia2;
        uint value = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, uint*, int>)vtbl[62])(uia2, &value);
        if (hr >= 0)
        {
            timeoutMs = value;
            return true;
        }

        return false;
    }

    #endregion

    #region IUIAutomationElement Vtable Invokers

    // IUIAutomationElement slot 4: GetRuntimeId
    public static int[]? GetRuntimeId(nint element)
    {
        if (element == 0)
        {
            return null;
        }

        void** vtbl = *(void***)element;
        nint psa = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, nint*, int>)vtbl[4])(element, &psa);
        if (hr < 0 || psa == 0)
        {
            return null;
        }

        try
        {
            if (SafeArrayGetLBound(psa, 1, out int lbound) < 0
                || SafeArrayGetUBound(psa, 1, out int ubound) < 0
                || ubound < lbound)
            {
                return null;
            }

            int length = ubound - lbound + 1;
            if (length <= 0 || length > 64)
            {
                return null;
            }

            if (SafeArrayAccessData(psa, out nint dataPtr) < 0 || dataPtr == 0)
            {
                return null;
            }

            try
            {
                int[] ids = new int[length];
                new ReadOnlySpan<int>((void*)dataPtr, length).CopyTo(ids);
                return ids;
            }
            finally
            {
                _ = SafeArrayUnaccessData(psa);
            }
        }
        finally
        {
            _ = SafeArrayDestroy(psa);
        }
    }

    // IUIAutomationElement slot 14: GetCurrentPatternAs
    public static ComPtr GetCurrentPatternAs(nint element, int patternId, in Guid riid)
    {
        if (element == 0)
        {
            return default;
        }

        Guid iid = riid;
        void** vtbl = *(void***)element;
        nint pattern = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, int, Guid*, nint*, int>)vtbl[14])(element, patternId, &iid, &pattern);
        return hr >= 0 ? new ComPtr(pattern) : default;
    }

    // IUIAutomationElement slot 20: get_CurrentProcessId
    public static int GetCurrentProcessId(nint element)
    {
        if (element == 0)
        {
            return 0;
        }

        void** vtbl = *(void***)element;
        int pid = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, int*, int>)vtbl[20])(element, &pid);
        return hr >= 0 ? pid : 0;
    }

    // IUIAutomationElement slot 21: get_CurrentControlType
    public static int GetCurrentControlType(nint element)
    {
        if (element == 0)
        {
            return 0;
        }

        void** vtbl = *(void***)element;
        int controlType = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, int*, int>)vtbl[21])(element, &controlType);
        return hr >= 0 ? controlType : 0;
    }

    // IUIAutomationElement slot 23: get_CurrentName
    public static string? GetCurrentName(nint element)
    {
        if (element == 0)
        {
            return null;
        }

        void** vtbl = *(void***)element;
        nint bstr = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, nint*, int>)vtbl[23])(element, &bstr);
        return hr >= 0 ? ReadAndFreeBstr(bstr) : FreeAndNullBstr(bstr);
    }

    // IUIAutomationElement slot 30: get_CurrentClassName
    public static string? GetCurrentClassName(nint element)
    {
        if (element == 0)
        {
            return null;
        }

        void** vtbl = *(void***)element;
        nint bstr = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, nint*, int>)vtbl[30])(element, &bstr);
        return hr >= 0 ? ReadAndFreeBstr(bstr) : FreeAndNullBstr(bstr);
    }

    // IUIAutomationElement slot 35: get_CurrentIsPassword (UIA_IsPasswordPropertyId)
    public static bool GetCurrentIsPassword(nint element)
    {
        if (element == 0)
        {
            return false;
        }

        void** vtbl = *(void***)element;
        int isPassword = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, int*, int>)vtbl[35])(element, &isPassword);
        return hr >= 0 && isPassword != 0;
    }

    // IUIAutomationElement slot 36: get_CurrentNativeWindowHandle
    public static nint GetCurrentNativeWindowHandle(nint element)
    {
        if (element == 0)
        {
            return 0;
        }

        void** vtbl = *(void***)element;
        nint hwnd = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, nint*, int>)vtbl[36])(element, &hwnd);
        return hr >= 0 ? hwnd : 0;
    }

    #endregion

    #region Pattern Vtable Invokers (TextPattern2 / TextPattern / ValuePattern)

    public static string? ReadSelectedTextFromElement(nint element, nint fallbackEditHwnd, int maxChars = MaxSelectionChars)
    {
        if (element != 0)
        {
            // 1. Prefer IUIAutomationTextPattern2::GetSelection()
            using (ComPtr tp2 = GetCurrentPatternAs(element, UIA_TextPattern2Id, IID_IUIAutomationTextPattern2))
            {
                if (!tp2.IsNull)
                {
                    string? selected = ReadSelectionFromTextPattern(tp2.Pointer, maxChars);
                    if (!string.IsNullOrWhiteSpace(selected))
                    {
                        return selected;
                    }
                }
            }

            // 2. Fallback to IUIAutomationTextPattern::GetSelection()
            using (ComPtr tp = GetCurrentPatternAs(element, UIA_TextPatternId, IID_IUIAutomationTextPattern))
            {
                if (!tp.IsNull)
                {
                    string? selected = ReadSelectionFromTextPattern(tp.Pointer, maxChars);
                    if (!string.IsNullOrWhiteSpace(selected))
                    {
                        return selected;
                    }
                }
            }
        }

        // 3. Fallback to classic Win32 EM_GETSEL + ValuePattern / WM_GETTEXT
        if (fallbackEditHwnd != 0)
        {
            string? editSelection = TryReadSelectionViaEmGetSel(element, fallbackEditHwnd, maxChars);
            if (!string.IsNullOrWhiteSpace(editSelection))
            {
                return editSelection;
            }
        }

        return null;
    }

    /// <summary>
    /// Reads the text content of a focused UIA element for post-dictation edit observation,
    /// bounding huge documents (&gt; 20,000 chars) to their trailing 4,000 characters without
    /// pulling multi-megabyte strings over UIA IPC.
    /// </summary>
    public static string? ReadFieldTextForObservation(
        nint element,
        nint fallbackHwnd,
        int maxDocumentChars = MaxObserverDocumentChars,
        int trailingSliceChars = ObserverTrailingSliceChars)
    {
        if (element != 0)
        {
            // 1. TextPattern2 / TextPattern: capped DocumentRange::GetText avoids multi-MB BSTR IPC.
            using (ComPtr tp2 = GetCurrentPatternAs(element, UIA_TextPattern2Id, IID_IUIAutomationTextPattern2))
            {
                if (!tp2.IsNull)
                {
                    string? text = ReadDocumentRangeBounded(tp2.Pointer, maxDocumentChars, trailingSliceChars);
                    if (text is not null)
                    {
                        return text;
                    }
                }
            }

            using (ComPtr tp = GetCurrentPatternAs(element, UIA_TextPatternId, IID_IUIAutomationTextPattern))
            {
                if (!tp.IsNull)
                {
                    string? text = ReadDocumentRangeBounded(tp.Pointer, maxDocumentChars, trailingSliceChars);
                    if (text is not null)
                    {
                        return text;
                    }
                }
            }

            // 2. Fallback to ValuePattern::get_CurrentValue
            string? valueText = ReadValuePatternText(element);
            if (valueText is not null)
            {
                return TruncateHugeDocument(valueText, maxDocumentChars, trailingSliceChars);
            }
        }

        // 3. Fallback to Win32 WM_GETTEXT with SendMessageTimeoutW
        if (fallbackHwnd != 0)
        {
            string? win32Text = TryReadWindowControlText(fallbackHwnd, maxCharsToFetch: 256_000);
            if (win32Text is not null)
            {
                return TruncateHugeDocument(win32Text, maxDocumentChars, trailingSliceChars);
            }
        }

        return null;
    }

    public static string TruncateHugeDocument(
        string text,
        int maxDocumentChars = MaxObserverDocumentChars,
        int trailingSliceChars = ObserverTrailingSliceChars)
    {
        if (text.Length <= maxDocumentChars)
        {
            return text;
        }

        int sliceLen = Math.Min(trailingSliceChars, text.Length);
        return text[^sliceLen..];
    }

    private static string? ReadSelectionFromTextPattern(nint textPattern, int maxChars)
    {
        // IUIAutomationTextPattern slot 5: GetSelection
        void** vtbl = *(void***)textPattern;
        nint rangeArrayPtr = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, nint*, int>)vtbl[5])(textPattern, &rangeArrayPtr);
        if (hr < 0 || rangeArrayPtr == 0)
        {
            return null;
        }

        using ComPtr rangeArray = new(rangeArrayPtr);
        void** arrayVtbl = *(void***)rangeArray.Pointer;

        // IUIAutomationTextRangeArray slot 3: get_Length
        int count = 0;
        if (((delegate* unmanaged[Stdcall]<nint, int*, int>)arrayVtbl[3])(rangeArray.Pointer, &count) < 0 || count <= 0)
        {
            return null;
        }

        int remaining = maxChars;
        StringBuilder? sb = null;
        string? singleResult = null;

        for (int i = 0; i < count && remaining > 0; i++)
        {
            // IUIAutomationTextRangeArray slot 4: GetElement
            nint rangePtr = 0;
            if (((delegate* unmanaged[Stdcall]<nint, int, nint*, int>)arrayVtbl[4])(rangeArray.Pointer, i, &rangePtr) < 0
                || rangePtr == 0)
            {
                continue;
            }

            using ComPtr range = new(rangePtr);
            string? chunk = GetTextRangeText(range.Pointer, remaining);
            if (string.IsNullOrEmpty(chunk))
            {
                continue;
            }

            if (chunk.Length > remaining)
            {
                chunk = chunk[..remaining];
            }

            if (singleResult is null && sb is null)
            {
                singleResult = chunk;
            }
            else
            {
                sb ??= new StringBuilder(singleResult);
                sb.Append(chunk);
            }

            remaining -= chunk.Length;
        }

        string? combined = sb is not null ? sb.ToString() : singleResult;
        if (string.IsNullOrWhiteSpace(combined))
        {
            return null;
        }

        return combined.Length > maxChars ? combined[..maxChars] : combined;
    }

    private static string? ReadDocumentRangeBounded(nint textPattern, int maxDocumentChars, int trailingSliceChars)
    {
        // IUIAutomationTextPattern slot 7: get_DocumentRange
        void** vtbl = *(void***)textPattern;
        nint docRangePtr = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, nint*, int>)vtbl[7])(textPattern, &docRangePtr);
        if (hr < 0 || docRangePtr == 0)
        {
            return null;
        }

        using ComPtr docRange = new(docRangePtr);

        // Request at most maxDocumentChars + 1 to detect huge documents without fetching megabytes.
        string? initial = GetTextRangeText(docRange.Pointer, maxDocumentChars + 1);
        if (initial is null)
        {
            return null;
        }

        if (initial.Length <= maxDocumentChars)
        {
            return initial;
        }

        // Document exceeds maxDocumentChars: collapse Start to End and move Start back trailingSliceChars.
        void** rangeVtbl = *(void***)docRange.Pointer;

        // IUIAutomationTextRange slot 3: Clone
        nint tailRangePtr = 0;
        if (((delegate* unmanaged[Stdcall]<nint, nint*, int>)rangeVtbl[3])(docRange.Pointer, &tailRangePtr) >= 0
            && tailRangePtr != 0)
        {
            using ComPtr tailRange = new(tailRangePtr);
            void** tailVtbl = *(void***)tailRange.Pointer;

            // Slot 15: MoveEndpointByRange(Start, docRange, End)
            int collapseHr = ((delegate* unmanaged[Stdcall]<nint, int, nint, int, int>)tailVtbl[15])(
                tailRange.Pointer,
                TextPatternRangeEndpoint_Start,
                docRange.Pointer,
                TextPatternRangeEndpoint_End);

            if (collapseHr >= 0)
            {
                // Slot 14: MoveEndpointByUnit(Start, Character, -trailingSliceChars, out moved)
                int moved = 0;
                int moveHr = ((delegate* unmanaged[Stdcall]<nint, int, int, int, int*, int>)tailVtbl[14])(
                    tailRange.Pointer,
                    TextPatternRangeEndpoint_Start,
                    TextUnit_Character,
                    -trailingSliceChars,
                    &moved);

                if (moveHr >= 0)
                {
                    string? tailText = GetTextRangeText(tailRange.Pointer, trailingSliceChars);
                    if (!string.IsNullOrEmpty(tailText))
                    {
                        return tailText.Length > trailingSliceChars ? tailText[^trailingSliceChars..] : tailText;
                    }
                }
            }
        }

        return TruncateHugeDocument(initial, maxDocumentChars, trailingSliceChars);
    }

    private static string? GetTextRangeText(nint textRange, int maxLength)
    {
        // IUIAutomationTextRange slot 12: GetText(int maxLength, BSTR* text)
        void** vtbl = *(void***)textRange;
        nint bstr = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, int, nint*, int>)vtbl[12])(textRange, maxLength, &bstr);
        return hr >= 0 ? ReadAndFreeBstr(bstr) : FreeAndNullBstr(bstr);
    }

    public static string? ReadValuePatternText(nint element)
    {
        using ComPtr vp = GetCurrentPatternAs(element, UIA_ValuePatternId, IID_IUIAutomationValuePattern);
        if (vp.IsNull)
        {
            return null;
        }

        // IUIAutomationValuePattern slot 4: get_CurrentValue
        void** vtbl = *(void***)vp.Pointer;
        nint bstr = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, nint*, int>)vtbl[4])(vp.Pointer, &bstr);
        return hr >= 0 ? ReadAndFreeBstr(bstr) : FreeAndNullBstr(bstr);
    }

    private static string? TryReadSelectionViaEmGetSel(nint element, nint editHwnd, int maxChars)
    {
        uint start = 0;
        uint end = 0;
        nint ok = SendMessageTimeoutW(
            editHwnd,
            EM_GETSEL,
            (nuint)(nint)(&start),
            (nint)(&end),
            SMTO_ABORTIFHUNG,
            100u,
            out _);

        if (ok == 0 || end <= start || start > 10_000_000u || end > 10_000_000u)
        {
            return null;
        }

        string? fullText = element != 0 ? ReadValuePatternText(element) : null;
        fullText ??= TryReadWindowControlText(editHwnd, maxCharsToFetch: 256_000);
        if (string.IsNullOrEmpty(fullText) || start >= (uint)fullText.Length)
        {
            return null;
        }

        int selStart = (int)start;
        int selEnd = Math.Min((int)end, fullText.Length);
        int selLength = Math.Min(selEnd - selStart, maxChars);
        if (selLength <= 0)
        {
            return null;
        }

        string slice = fullText.Substring(selStart, selLength);
        return string.IsNullOrWhiteSpace(slice) ? null : slice;
    }

    public static string? TryReadWindowControlText(nint hwnd, int maxCharsToFetch)
    {
        if (hwnd == 0)
        {
            return null;
        }

        nint lenOk = SendMessageTimeoutW(
            hwnd,
            WM_GETTEXTLENGTH,
            0,
            0,
            SMTO_ABORTIFHUNG,
            100u,
            out nuint rawLen);

        if (lenOk == 0 || rawLen == 0)
        {
            return null;
        }

        int length = (int)Math.Min(rawLen, (nuint)maxCharsToFetch);
        char[] buffer = new char[length + 1];
        fixed (char* ptr = buffer)
        {
            nint getOk = SendMessageTimeoutW(
                hwnd,
                WM_GETTEXT,
                (nuint)buffer.Length,
                (nint)ptr,
                SMTO_ABORTIFHUNG,
                100u,
                out nuint copied);

            if (getOk == 0 || copied == 0)
            {
                return null;
            }

            int actual = (int)Math.Min(copied, (nuint)length);
            return new string(ptr, 0, actual);
        }
    }

    public static bool IsWin32EditPasswordControl(nint hwnd)
    {
        if (hwnd == 0)
        {
            return false;
        }

        string className = Win32Native.GetWindowClassNameSafe(hwnd);
        if (string.IsNullOrEmpty(className))
        {
            return false;
        }

        bool isEditClass = string.Equals(className, "Edit", StringComparison.OrdinalIgnoreCase)
            || className.Contains("RichEdit", StringComparison.OrdinalIgnoreCase);
        if (!isEditClass)
        {
            return false;
        }

        uint style = (uint)Win32Native.GetWindowLongPtr(hwnd, Win32Native.GWL_STYLE);
        return (style & ES_PASSWORD) != 0;
    }

    private static string? ReadAndFreeBstr(nint bstr)
    {
        if (bstr == 0)
        {
            return null;
        }

        try
        {
            return Marshal.PtrToStringBSTR(bstr);
        }
        finally
        {
            SysFreeString(bstr);
        }
    }

    private static string? FreeAndNullBstr(nint bstr)
    {
        if (bstr != 0)
        {
            SysFreeString(bstr);
        }

        return null;
    }

    #endregion
}

/// <summary>
/// Dedicated single-thread MTA worker hosting a single <c>IUIAutomation</c> COM instance
/// (<c>CLSID_CUIAutomation8</c> with 150 ms Connection &amp; Transaction timeouts, falling back to
/// <c>CLSID_CUIAutomation</c>). Guarantees deterministic COM release and <c>CoUninitialize</c> on disposal.
/// </summary>
internal sealed class UiaMtaWorker : IDisposable
{
    private readonly object _lifecycleLock = new();
    private readonly uint _connectionTimeoutMs;
    private readonly uint _transactionTimeoutMs;

    private BlockingCollection<Action<nint>>? _queue;
    private Thread? _workerThread;
    private bool _started;
    private bool _disposed;

    public uint ConnectionTimeoutMs => _connectionTimeoutMs;
    public uint TransactionTimeoutMs => _transactionTimeoutMs;

    public bool IsInitialized { get; private set; }
    public bool SupportsTimeouts { get; private set; }

    public UiaMtaWorker(
        uint connectionTimeoutMs = UiaComInterop.DefaultUiaTimeoutMs,
        uint transactionTimeoutMs = UiaComInterop.DefaultUiaTimeoutMs)
    {
        _connectionTimeoutMs = connectionTimeoutMs;
        _transactionTimeoutMs = transactionTimeoutMs;
    }

    public Task<T> RunAsync<T>(Func<nint, T> work, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        cancellationToken.ThrowIfCancellationRequested();

        BlockingCollection<Action<nint>>? queue = EnsureStarted();
        if (queue is null)
        {
            return Task.FromException<T>(new ObjectDisposedException(nameof(UiaMtaWorker)));
        }

        TaskCompletionSource<T> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationTokenRegistration ctr = cancellationToken.CanBeCanceled
            ? cancellationToken.Register(static state => ((TaskCompletionSource<T>)state!).TrySetCanceled(), tcs)
            : default;

        try
        {
            queue.Add(uia =>
            {
                try
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        tcs.TrySetCanceled(cancellationToken);
                        return;
                    }

                    T result = work(uia);
                    tcs.TrySetResult(result);
                }
                catch (OperationCanceledException oce)
                {
                    tcs.TrySetCanceled(oce.CancellationToken);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
                finally
                {
                    ctr.Dispose();
                }
            });
        }
        catch (InvalidOperationException)
        {
            ctr.Dispose();
            tcs.TrySetException(new ObjectDisposedException(nameof(UiaMtaWorker)));
        }

        return tcs.Task;
    }

    public void Dispose()
    {
        BlockingCollection<Action<nint>>? queue;
        Thread? thread;

        lock (_lifecycleLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            queue = _queue;
            thread = _workerThread;
            _queue = null;
            _workerThread = null;
        }

        queue?.CompleteAdding();

        bool joined = true;
        if (thread is not null && !ReferenceEquals(Thread.CurrentThread, thread))
        {
            joined = thread.Join(TimeSpan.FromSeconds(2));
        }

        if (joined)
        {
            queue?.Dispose();
        }
    }

    private BlockingCollection<Action<nint>>? EnsureStarted()
    {
        ManualResetEventSlim? ready = null;
        Thread? threadToStart = null;
        BlockingCollection<Action<nint>>? queue;

        lock (_lifecycleLock)
        {
            if (_disposed)
            {
                return null;
            }

            if (_started)
            {
                return _queue;
            }

            _started = true;
            queue = new BlockingCollection<Action<nint>>();
            _queue = queue;
            ready = new ManualResetEventSlim(false);
            ManualResetEventSlim capturedReady = ready;
            BlockingCollection<Action<nint>> capturedQueue = queue;

            threadToStart = new Thread(() => RunWorkerLoop(capturedQueue, capturedReady))
            {
                IsBackground = true,
                Name = "VoiceMore.UiaMtaWorker",
            };
            threadToStart.SetApartmentState(ApartmentState.MTA);
            _workerThread = threadToStart;
        }

        threadToStart.Start();
        try
        {
            ready.Wait(TimeSpan.FromSeconds(3));
        }
        finally
        {
            ready.Dispose();
        }

        return queue;
    }

    private void RunWorkerLoop(BlockingCollection<Action<nint>> queue, ManualResetEventSlim ready)
    {
        int coInitHr = Win32Native.CoInitializeEx(0, Win32Native.COINIT_MULTITHREADED);
        bool mustUninit = coInitHr is Win32Native.S_OK or Win32Native.S_FALSE;
        ComPtr uia = default;

        bool readySignaled = false;
        try
        {
            // Prefer CLSID_CUIAutomation8 (IUIAutomation2) so ConnectionTimeout and TransactionTimeout apply.
            int hr = Win32Native.CoCreateInstance(
                in UiaComInterop.CLSID_CUIAutomation8,
                0,
                Win32Native.CLSCTX_INPROC_SERVER,
                in UiaComInterop.IID_IUIAutomation2,
                out nint uia2Ptr);

            if (hr >= 0 && uia2Ptr != 0)
            {
                uia = new ComPtr(uia2Ptr);
                bool connOk = UiaComInterop.TrySetConnectionTimeout(uia.Pointer, _connectionTimeoutMs);
                bool txOk = UiaComInterop.TrySetTransactionTimeout(uia.Pointer, _transactionTimeoutMs);
                SupportsTimeouts = connOk && txOk;
                IsInitialized = true;
            }
            else
            {
                hr = Win32Native.CoCreateInstance(
                    in UiaComInterop.CLSID_CUIAutomation,
                    0,
                    Win32Native.CLSCTX_INPROC_SERVER,
                    in UiaComInterop.IID_IUIAutomation,
                    out nint uiaPtr);

                if (hr >= 0 && uiaPtr != 0)
                {
                    uia = new ComPtr(uiaPtr);
                    SupportsTimeouts = false;
                    IsInitialized = true;
                }
            }

            try
            {
                ready.Set();
                readySignaled = true;
            }
            catch (ObjectDisposedException)
            {
                // EnsureStarted timed out and disposed ready.
            }

            try
            {
                foreach (Action<nint> item in queue.GetConsumingEnumerable())
                {
                    item(uia.Pointer);
                }
            }
            catch (ObjectDisposedException)
            {
                // Queue disposed concurrently during shutdown after join timeout.
            }
            catch (InvalidOperationException)
            {
                // Collection completed during teardown.
            }
        }
        finally
        {
            IsInitialized = false;
            uia.Dispose();
            if (mustUninit)
            {
                Win32Native.CoUninitialize();
            }

            if (!readySignaled)
            {
                try
                {
                    ready.Set();
                }
                catch (ObjectDisposedException)
                {
                    // EnsureStarted already disposed ready.
                }
            }

            if (_disposed)
            {
                try
                {
                    queue.Dispose();
                }
                catch (ObjectDisposedException)
                {
                    // Already disposed on the Dispose() thread.
                }
            }
        }
    }
}

/// <summary>
/// Resolved Win32 window and process identity (after UWP <c>ApplicationFrameHost.exe</c> unwrapping).
/// </summary>
internal readonly record struct ResolvedWindowIdentity(
    nint WindowHandle,
    uint ProcessId,
    uint ThreadId,
    string ExecutablePath,
    string ExeName,
    string DisplayName,
    bool IsUnwrappedUwp);

/// <summary>
/// Shared Win32 window/process resolution, UWP unwrapping, elevation check, and floating-overlay
/// inspection helpers used by <see cref="UiaContextCapture"/> and <see cref="UiaPostDictationEditObserver"/>.
/// </summary>
internal static class WindowIdentityResolver
{
    private const int DisplayNameCacheMaxEntries = 256;
    private static readonly ConcurrentDictionary<string, string> DisplayNameCache = new(StringComparer.OrdinalIgnoreCase);

    public static ResolvedWindowIdentity ResolveWindow(nint hwnd)
    {
        if (hwnd == 0 || !Win32Native.IsWindow(hwnd))
        {
            return new ResolvedWindowIdentity(0, 0, 0, string.Empty, string.Empty, "Unknown", IsUnwrappedUwp: false);
        }

        uint threadId = Win32Native.GetWindowThreadProcessId(hwnd, out uint pid);
        (string exePath, string exeName) = QueryProcessPathAndName(pid);
        bool unwrappedUwp = false;

        if (string.Equals(exeName, "ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase))
        {
            if (TryUnwrapApplicationFrameHost(hwnd, pid, out uint realPid, out string realPath, out string realExe))
            {
                pid = realPid;
                exePath = realPath;
                exeName = realExe;
                unwrappedUwp = true;
            }
        }

        string displayName = ResolveDisplayName(exePath, exeName);
        return new ResolvedWindowIdentity(hwnd, pid, threadId, exePath, exeName, displayName, unwrappedUwp);
    }

    public static (string FullPath, string ExeName) QueryProcessPathAndName(uint pid)
    {
        if (pid == 0)
        {
            return (string.Empty, string.Empty);
        }

        nint hProcess = Win32Native.OpenProcess(Win32Native.PROCESS_QUERY_LIMITED_INFORMATION, bInheritHandle: false, pid);
        if (hProcess == 0)
        {
            return (string.Empty, string.Empty);
        }

        try
        {
            string? fullPath = Win32Native.QueryProcessImagePath(hProcess);
            if (string.IsNullOrWhiteSpace(fullPath))
            {
                return (string.Empty, string.Empty);
            }

            string exeName = Path.GetFileName(fullPath);
            return (fullPath, exeName);
        }
        finally
        {
            _ = Win32Native.CloseHandle(hProcess);
        }
    }

    public static string ResolveDisplayName(string executablePath, string exeName)
    {
        if (!string.IsNullOrWhiteSpace(executablePath))
        {
            if (DisplayNameCache.TryGetValue(executablePath, out string? cached))
            {
                return cached;
            }

            string resolved = ReadFileDescriptionOrFallback(executablePath, exeName);
            if (DisplayNameCache.Count >= DisplayNameCacheMaxEntries)
            {
                DisplayNameCache.Clear();
            }

            DisplayNameCache[executablePath] = resolved;
            return resolved;
        }

        return FriendlyNameFromExe(exeName);
    }

    public static unsafe bool IsCurrentProcessElevated()
    {
        if (!Win32Native.OpenProcessToken(Win32Native.GetCurrentProcess(), Win32Native.TOKEN_QUERY, out nint tokenHandle)
            || tokenHandle == 0)
        {
            return false;
        }

        try
        {
            Win32Native.TOKEN_ELEVATION elevation = default;
            bool ok = Win32Native.GetTokenInformation(
                tokenHandle,
                Win32Native.TokenElevationClass,
                &elevation,
                (uint)sizeof(Win32Native.TOKEN_ELEVATION),
                out _);
            return ok && elevation.TokenIsElevated != 0;
        }
        finally
        {
            _ = Win32Native.CloseHandle(tokenHandle);
        }
    }

    /// <summary>
    /// Detects whether <paramref name="targetPid"/> is elevated relative to the current process
    /// (causing UIPI to block input injection from a standard-integrity VoiceMore process).
    /// </summary>
    public static unsafe bool IsTargetElevatedRelativeToSelf(uint targetPid, bool? cachedSelfElevated = null)
    {
        if (targetPid == 0)
        {
            return false;
        }

        bool selfElevated = cachedSelfElevated ?? IsCurrentProcessElevated();
        if (selfElevated)
        {
            // When VoiceMore itself is elevated, UIPI does not block elevated foreground windows.
            return false;
        }

        if (targetPid == Win32Native.GetCurrentProcessId())
        {
            return false;
        }

        nint hProcess = Win32Native.OpenProcess(Win32Native.PROCESS_QUERY_LIMITED_INFORMATION, bInheritHandle: false, targetPid);
        if (hProcess == 0)
        {
            return Marshal.GetLastWin32Error() == Win32Native.ERROR_ACCESS_DENIED;
        }

        try
        {
            if (!Win32Native.OpenProcessToken(hProcess, Win32Native.TOKEN_QUERY, out nint tokenHandle) || tokenHandle == 0)
            {
                // From a medium-integrity user process, OpenProcessToken(TOKEN_QUERY) fails with
                // ERROR_ACCESS_DENIED on high-integrity (Administrator) and SYSTEM processes.
                return Marshal.GetLastWin32Error() == Win32Native.ERROR_ACCESS_DENIED;
            }

            try
            {
                Win32Native.TOKEN_ELEVATION elevation = default;
                bool ok = Win32Native.GetTokenInformation(
                    tokenHandle,
                    Win32Native.TokenElevationClass,
                    &elevation,
                    (uint)sizeof(Win32Native.TOKEN_ELEVATION),
                    out _);
                return ok && elevation.TokenIsElevated != 0;
            }
            finally
            {
                _ = Win32Native.CloseHandle(tokenHandle);
            }
        }
        finally
        {
            _ = Win32Native.CloseHandle(hProcess);
        }
    }

    public static bool IsWin32FloatingOverlayWindow(nint hwnd)
    {
        if (hwnd == 0 || !Win32Native.IsWindow(hwnd))
        {
            return false;
        }

        nint rootHwnd = Win32Native.GetAncestor(hwnd, Win32Native.GA_ROOT);
        if (rootHwnd == 0)
        {
            rootHwnd = hwnd;
        }

        uint exStyle = (uint)Win32Native.GetWindowLongPtr(rootHwnd, Win32Native.GWL_EXSTYLE);
        if ((exStyle & (Win32Native.WS_EX_NOACTIVATE | Win32Native.WS_EX_TOOLWINDOW)) != 0)
        {
            return true;
        }

        uint style = (uint)Win32Native.GetWindowLongPtr(rootHwnd, Win32Native.GWL_STYLE);
        nint owner = UiaComInterop.GetWindow(rootHwnd, UiaComInterop.GW_OWNER);
        if (owner != 0 && (style & Win32Native.WS_POPUP) != 0)
        {
            return true;
        }

        string className = Win32Native.GetWindowClassNameSafe(rootHwnd);
        if (className.Contains("Popup", StringComparison.OrdinalIgnoreCase)
            || string.Equals(className, "Windows.UI.Core.CoreWindow", StringComparison.OrdinalIgnoreCase))
        {
            // Standalone top-level CoreWindow (not hosted inside ApplicationFrameHost) is used by
            // SearchHost, StartMenuExperienceHost, and shell flyouts.
            return true;
        }

        return false;
    }

    public static bool IsEmbeddedWindowsHelper(
        string? focusedExePath,
        string? focusedExeName,
        string? frontExePath)
    {
        if (string.IsNullOrWhiteSpace(focusedExePath) && string.IsNullOrWhiteSpace(focusedExeName))
        {
            return false;
        }

        if (string.Equals(focusedExeName, "msedgewebview2.exe", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(focusedExePath) && !string.IsNullOrWhiteSpace(frontExePath))
        {
            if (string.Equals(focusedExePath, frontExePath, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            string? frontDir = Path.GetDirectoryName(frontExePath);
            if (!string.IsNullOrEmpty(frontDir)
                && FocusGuardPolicy.IsEmbeddedHelperBundle(focusedExePath, frontDir))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsWindowCloaked(nint hwnd)
    {
        if (hwnd == 0)
        {
            return false;
        }

        int hr = UiaComInterop.DwmGetWindowAttribute(hwnd, UiaComInterop.DWMWA_CLOAKED, out int cloaked, sizeof(int));
        return hr >= 0 && cloaked != 0;
    }

    private static bool TryUnwrapApplicationFrameHost(
        nint frameHwnd,
        uint framePid,
        out uint realPid,
        out string realExePath,
        out string realExeName)
    {
        uint bestPid = 0;
        string bestPath = string.Empty;
        string bestExe = string.Empty;
        bool foundCoreWindow = false;

        Win32Native.EnumWindowsProc enumProc = (childHwnd, lParam) =>
        {
            _ = lParam;
            _ = Win32Native.GetWindowThreadProcessId(childHwnd, out uint childPid);
            if (childPid == 0 || childPid == framePid)
            {
                return true;
            }

            (string path, string exe) = QueryProcessPathAndName(childPid);
            if (string.IsNullOrEmpty(exe)
                || string.Equals(exe, "ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            string className = Win32Native.GetWindowClassNameSafe(childHwnd);
            bool isCoreWindow = string.Equals(className, "Windows.UI.Core.CoreWindow", StringComparison.OrdinalIgnoreCase);

            if (isCoreWindow || bestPid == 0)
            {
                bestPid = childPid;
                bestPath = path;
                bestExe = exe;
                foundCoreWindow = isCoreWindow;
            }

            // Stop immediately once we find the canonical UWP CoreWindow child.
            return !foundCoreWindow;
        };

        _ = UiaComInterop.EnumChildWindows(frameHwnd, enumProc, 0);
        GC.KeepAlive(enumProc);

        if (bestPid != 0)
        {
            realPid = bestPid;
            realExePath = bestPath;
            realExeName = bestExe;
            return true;
        }

        realPid = 0;
        realExePath = string.Empty;
        realExeName = string.Empty;
        return false;
    }

    private static string ReadFileDescriptionOrFallback(string executablePath, string exeName)
    {
        try
        {
            FileVersionInfo info = FileVersionInfo.GetVersionInfo(executablePath);
            string? description = info.FileDescription?.Trim();
            if (!string.IsNullOrWhiteSpace(description))
            {
                return description;
            }
        }
        catch
        {
            // Fall back to friendly exe name when version info cannot be read.
        }

        return FriendlyNameFromExe(exeName);
    }

    private static string FriendlyNameFromExe(string? exeName)
    {
        if (string.IsNullOrWhiteSpace(exeName))
        {
            return "Unknown";
        }

        string withoutExt = Path.GetFileNameWithoutExtension(exeName.Trim());
        return string.IsNullOrWhiteSpace(withoutExt) ? exeName.Trim() : withoutExt;
    }
}
