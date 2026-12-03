using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace TileWall.Shell.Interop;

internal static class TaskbarSearchHandoff
{
    private const int HandoffTimeoutMs = 2500;
    private const int RetryIntervalMs = 40;
    private const int SearchStartupSettleMs = 200;
    private const int QuerySettleMs = 150;
    private const uint AutomationTimeoutMs = 250;
    private const int EditControlType = 50004;
    private const int ValuePatternId = 10002;

    private static readonly (string Package, string Executable)[] SearchHosts =
    [
        ("MicrosoftWindows.Client.CBS_cw5n1h2txyewy", "SearchHost.exe"),
        ("MicrosoftWindows.Client.Core_cw5n1h2txyewy", "SearchHost.exe"),
        ("Microsoft.Windows.Search_cw5n1h2txyewy", "SearchApp.exe"),
        ("Microsoft.Windows.Cortana_cw5n1h2txyewy", "SearchUI.exe"),
    ];

    private readonly record struct SearchWindow(nint Window, uint ThreadId, uint ProcessId)
    {
        internal bool StillOwnsWindow() =>
            Win32Api.GetWindowThreadProcessId(Window, out var processId) == ThreadId && processId == ProcessId;
    }

    internal static Task<bool> TryHandoffAsync(string query, nint initiatingWindow, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested) return Task.FromResult(false);
        var deadline = Environment.TickCount64 + HandoffTimeoutMs;
        return Task.Run(() => query.Length == 0
            ? WaitForSearchWindow(initiatingWindow, deadline, cancellationToken, out _)
            : TryFill(query, initiatingWindow, deadline, cancellationToken));
    }

    private static bool TryFill(string query, nint initiatingWindow, long deadline, CancellationToken cancellationToken)
    {
        if (!WaitForSearchWindow(initiatingWindow, deadline, cancellationToken, out var target)) return false;

        // UIA client calls and their references stay on this MTA worker.
        if (CoInitializeEx(0, 0) < 0) return false;
        nint automation = 0, walker = 0;
        try
        {
            var clsid = new Guid("e22ad333-b25f-460c-83d0-0581107395c9"); // CUIAutomation8
            var iid = new Guid("34723aff-0c9d-49d0-9896-7ab52df8cd8a"); // IUIAutomation2
            if (CoCreateInstance(ref clsid, 0, 1, ref iid, out automation) < 0 || automation == 0 ||
                Method<SetUInt>(automation, 61)(automation, AutomationTimeoutMs) < 0 || // put_ConnectionTimeout
                Method<SetUInt>(automation, 63)(automation, AutomationTimeoutMs) < 0 || // put_TransactionTimeout
                Method<GetPointer>(automation, 16)(automation, out walker) < 0 || walker == 0) // RawViewWalker
                return false;

            while (CanContinue(deadline, cancellationToken))
            {
                var foreground = GetForegroundWindow();
                if (foreground != 0)
                {
                    if (foreground != target.Window || !target.StillOwnsWindow()) return false;
                    if (TryFillFocusedEdit(automation, walker, target, query, deadline, cancellationToken) is { } filled)
                        return filled;
                }
                if (!WaitForNextSample(deadline, cancellationToken)) break;
            }
            return false;
        }
        finally
        {
            Release(walker);
            Release(automation);
            CoUninitialize();
        }
    }

    private static bool WaitForSearchWindow(nint initiatingWindow, long deadline, CancellationToken cancellationToken,
        out SearchWindow target)
    {
        target = default;
        while (CanContinue(deadline, cancellationToken))
        {
            var foreground = GetForegroundWindow();
            if (foreground != 0 && foreground != initiatingWindow)
                return TryIdentifySearchWindow(foreground, out target);
            if (!WaitForNextSample(deadline, cancellationToken)) break;
        }
        return false;
    }

    private static bool TryIdentifySearchWindow(nint window, out SearchWindow target)
    {
        target = default;
        var threadId = Win32Api.GetWindowThreadProcessId(window, out var processId);
        if (threadId == 0 || processId == 0) return false;

        using var process = new SafeProcessHandle(Win32Api.OpenProcess(
            Win32Api.ProcessQueryLimitedInformation, false, processId), ownsHandle: true);
        if (process.IsInvalid) return false;

        var imagePath = new StringBuilder(512);
        var length = (uint)imagePath.Capacity;
        if (!Win32Api.QueryFullProcessImageNameW(process.DangerousGetHandle(), 0, imagePath, ref length)) return false;
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (windows.Length == 0) return false;

        var image = imagePath.ToString();
        foreach (var host in SearchHosts)
        {
            if (!string.Equals(image, Path.Combine(windows, "SystemApps", host.Package, host.Executable),
                    StringComparison.OrdinalIgnoreCase)) continue;

            target = new(window, threadId, processId);
            return target.StillOwnsWindow();
        }
        return false;
    }

    // null means the search window has not finished focusing its edit. A write attempt is always terminal.
    private static bool? TryFillFocusedEdit(nint automation, nint walker, SearchWindow target, string query,
        long deadline, CancellationToken cancellationToken)
    {
        nint edit = 0, valuePattern = 0, focused = 0, readback = 0;
        try
        {
            if (Method<GetPointer>(automation, 8)(automation, out edit) < 0 || edit == 0 || // GetFocusedElement
                !IsFocusedEdit(edit, target.ProcessId) ||
                !BelongsToWindow(walker, edit, target.Window, deadline, cancellationToken)) return null;

            var valuePatternIid = new Guid("a94cd8b1-0844-4cd6-9d2d-640537ab39e9");
            if (Method<GetPatternAs>(edit, 14)(edit, ValuePatternId, ref valuePatternIid, out valuePattern) < 0 ||
                valuePattern == 0 || ReadFlag(valuePattern, 5) != false) return null; // CurrentIsReadOnly

            // Windows can focus its edit before startup finishes clearing the initial query.
            if (!WaitForSettle(SearchStartupSettleMs, deadline, cancellationToken)) return false;
            if (!CanContinue(deadline, cancellationToken) ||
                !TryIdentifySearchWindow(target.Window, out var verified) || verified != target) return false;

            if (Method<GetPointer>(automation, 8)(automation, out focused) < 0 || focused == 0 ||
                Method<CompareElements>(automation, 3)(automation, edit, focused, out var same) < 0 || same == 0 ||
                ReadFlag(focused, 28) != true || ReadFlag(focused, 26) != true) return null;

            if (GetForegroundWindow() != target.Window || !target.StillOwnsWindow() ||
                !CanContinue(deadline, cancellationToken)) return false;

            return Method<SetValue>(valuePattern, 3)(valuePattern, query) >= 0 &&
                WaitForSettle(QuerySettleMs, deadline, cancellationToken) &&
                Method<GetPointer>(valuePattern, 4)(valuePattern, out readback) >= 0 && readback != 0 &&
                string.Equals(Marshal.PtrToStringBSTR(readback), query, StringComparison.Ordinal) &&
                GetForegroundWindow() == target.Window && target.StillOwnsWindow() &&
                !cancellationToken.IsCancellationRequested;
        }
        finally
        {
            if (readback != 0) Marshal.FreeBSTR(readback);
            Release(focused);
            Release(valuePattern);
            Release(edit);
        }
    }

    private static bool IsFocusedEdit(nint element, uint processId) =>
        ReadInt(element, 20) == processId && // CurrentProcessId
        ReadInt(element, 21) == EditControlType && // CurrentControlType
        ReadFlag(element, 26) == true && // CurrentHasKeyboardFocus
        ReadFlag(element, 28) == true && // CurrentIsEnabled
        ReadFlag(element, 35) == false && // CurrentIsPassword
        ReadFlag(element, 38) == false; // CurrentIsOffscreen

    private static bool BelongsToWindow(nint walker, nint element, nint window, long deadline,
        CancellationToken cancellationToken)
    {
        // XAML descendants may have no HWND of their own. Match the exact foreground HWND in their raw ancestry.
        nint ancestor = 0;
        var current = element;
        try
        {
            for (var depth = 0; depth < 32 && CanContinue(deadline, cancellationToken); depth++)
            {
                if (Method<GetPointer>(current, 36)(current, out var handle) < 0) return false; // CurrentNativeWindowHandle
                if (handle == window) return true;
                var result = Method<GetParentElement>(walker, 3)(walker, current, out var parent);
                Release(ancestor);
                ancestor = parent;
                if (result < 0 || ancestor == 0) return false;
                current = ancestor;
            }
            return false;
        }
        finally { Release(ancestor); }
    }

    private static bool CanContinue(long deadline, CancellationToken cancellationToken) =>
        !cancellationToken.IsCancellationRequested && Environment.TickCount64 < deadline;

    private static bool WaitForSettle(int milliseconds, long deadline, CancellationToken cancellationToken) =>
        deadline - Environment.TickCount64 > milliseconds && !cancellationToken.WaitHandle.WaitOne(milliseconds);

    private static bool WaitForNextSample(long deadline, CancellationToken cancellationToken)
    {
        var remaining = deadline - Environment.TickCount64;
        return remaining > 0 && !cancellationToken.WaitHandle.WaitOne((int)Math.Min(remaining, RetryIntervalMs));
    }

    private static int? ReadInt(nint instance, int slot) =>
        Method<GetInt>(instance, slot)(instance, out var value) >= 0 ? value : null;

    private static bool? ReadFlag(nint instance, int slot) =>
        ReadInt(instance, slot) is { } value ? value != 0 : null;

    // Vtable slots and native types are from the Windows SDK 10.0.26100.0 UIAutomationClient.h.
    private static T Method<T>(nint instance, int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * nint.Size));

    private static void Release(nint instance)
    {
        if (instance != 0) Marshal.Release(instance);
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SetUInt(nint self, uint value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetPointer(nint self, out nint value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetInt(nint self, out int value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetParentElement(nint self, nint element, out nint parent);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CompareElements(nint self, nint first, nint second, out int same);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetPatternAs(nint self, int pattern, ref Guid iid, out nint value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SetValue(nint self, [MarshalAs(UnmanagedType.BStr)] string value);

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("ole32.dll")] private static extern int CoInitializeEx(nint reserved, uint coInit);
    [DllImport("ole32.dll")] private static extern void CoUninitialize();
    [DllImport("ole32.dll")] private static extern int CoCreateInstance(ref Guid clsid, nint outer, uint context, ref Guid iid, out nint instance);
}
