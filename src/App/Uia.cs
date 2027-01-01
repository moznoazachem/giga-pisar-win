// The text selection of the focused control, read through the COM UI Automation client
// (IUIAutomation), by its vtable.
//
// Not System.Windows.Automation: on Windows 11 22H2/23H2 its TextPatternRange.GetText dies with
// an access violation inside UIAutomationCore, which no catch block stops, so the whole app went
// down after a dictation into a Chromium window (#23). The COM client is the one Inspect and
// screen readers use, and it does not go through that code.

using System.Runtime.InteropServices;

namespace GigaPisar.App;

internal static unsafe class Uia
{
    private const int TextPatternId = 10014;
    private static readonly Guid ClsidAutomation = new("ff48dba4-60ef-4201-aa87-54103eef594e");
    private static readonly Guid IidAutomation = new("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee");
    private static readonly Guid IidTextPattern = new("32eba289-3583-42c9-9c59-3b6d9a1e9b6a");

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(in Guid clsid, IntPtr outer, uint context, in Guid iid, out IntPtr instance);
    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr reserved, uint model);
    [DllImport("oleaut32.dll")]
    private static extern void SysFreeString(IntPtr bstr);

    private static readonly object Gate = new();
    private static IntPtr _automation;

    /// <summary>One client for the life of the app; it lives in the multithreaded apartment, where the pool threads are.</summary>
    private static IntPtr Automation()
    {
        CoInitializeEx(IntPtr.Zero, 0);   // COINIT_MULTITHREADED; "already done" is fine
        lock (Gate)
        {
            if (_automation == IntPtr.Zero)
                Marshal.ThrowExceptionForHR(CoCreateInstance(ClsidAutomation, IntPtr.Zero, 1 /* in-process */, IidAutomation, out _automation));
            return _automation;
        }
    }

    private static void** Table(IntPtr com) => *(void***)com;

    private static void Release(IntPtr com)
    {
        if (com != IntPtr.Zero) Marshal.Release(com);
    }

    /// <summary>A text range of another app. Dispose it.</summary>
    internal sealed class Range(IntPtr com) : IDisposable
    {
        private IntPtr _com = com;

        /// <summary>IUIAutomationTextRange::GetText.</summary>
        public string Text(int maxLength)
        {
            IntPtr bstr = IntPtr.Zero;
            Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<IntPtr, int, IntPtr*, int>)Table(_com)[12])(_com, maxLength, &bstr));
            if (bstr == IntPtr.Zero) return "";
            try { return Marshal.PtrToStringBSTR(bstr); }
            finally { SysFreeString(bstr); }
        }

        /// <summary>IUIAutomationTextRange::Clone.</summary>
        public Range Clone()
        {
            IntPtr copy = IntPtr.Zero;
            Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Table(_com)[3])(_com, &copy));
            if (copy == IntPtr.Zero) throw new InvalidOperationException("no clone");
            return new Range(copy);
        }

        /// <summary>Moves the start one character back; false at the very start of the text.</summary>
        public bool StartBackOneChar()
        {
            int moved = 0;
            // IUIAutomationTextRange::MoveEndpointByUnit(TextPatternRangeEndpoint_Start, TextUnit_Character, -1)
            Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<IntPtr, int, int, int, int*, int>)Table(_com)[14])(_com, 0, 0, -1, &moved));
            return moved != 0;
        }

        public void Dispose()
        {
            Release(_com);
            _com = IntPtr.Zero;
        }
    }

    /// <summary>True when the focused control hides what is typed into it; null when that cannot be told.</summary>
    public static bool? FocusedIsPassword()
    {
        IntPtr automation = Automation(), element = IntPtr.Zero;
        try
        {
            int hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Table(automation)[8])(automation, &element);
            if (hr < 0 || element == IntPtr.Zero) return null;
            int password = 0;
            // IUIAutomationElement::get_CurrentIsPassword
            hr = ((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)Table(element)[35])(element, &password);
            return hr < 0 ? null : password != 0;
        }
        finally { Release(element); }
    }

    /// <summary>
    /// The selection of the focused control as text ranges (a bare caret is one empty range),
    /// or null when the control does not expose its text through UI Automation.
    /// The caller disposes the ranges.
    /// </summary>
    public static Range[]? FocusedSelection()
    {
        IntPtr automation = Automation(), element = IntPtr.Zero, pattern = IntPtr.Zero, text = IntPtr.Zero, array = IntPtr.Zero;
        try
        {
            // IUIAutomation::GetFocusedElement
            int hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Table(automation)[8])(automation, &element);
            if (hr < 0 || element == IntPtr.Zero) return null;
            // IUIAutomationElement::GetCurrentPattern
            hr = ((delegate* unmanaged[Stdcall]<IntPtr, int, IntPtr*, int>)Table(element)[16])(element, TextPatternId, &pattern);
            if (hr < 0 || pattern == IntPtr.Zero) return null;
            if (Marshal.QueryInterface(pattern, in IidTextPattern, out text) < 0 || text == IntPtr.Zero) return null;
            // IUIAutomationTextPattern::GetSelection
            Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Table(text)[5])(text, &array));
            if (array == IntPtr.Zero) return [];
            int count = 0;
            // IUIAutomationTextRangeArray::get_Length, ::GetElement
            Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)Table(array)[3])(array, &count));
            var ranges = new List<Range>(count);
            try
            {
                for (int i = 0; i < count; i++)
                {
                    IntPtr range = IntPtr.Zero;
                    Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<IntPtr, int, IntPtr*, int>)Table(array)[4])(array, i, &range));
                    if (range != IntPtr.Zero) ranges.Add(new Range(range));
                }
            }
            catch
            {
                foreach (var r in ranges) r.Dispose();
                throw;
            }
            return ranges.ToArray();
        }
        finally
        {
            Release(array);
            Release(text);
            Release(pattern);
            Release(element);
        }
    }
}
