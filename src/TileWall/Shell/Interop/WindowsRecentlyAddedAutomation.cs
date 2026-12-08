using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32;

namespace TileWall.Shell.Interop;

/// <summary>Reads the current session's realized, verified Start menu list without opening it.</summary>
internal static class WindowsRecentlyAddedAutomation
{
    private const string HostName = "StartMenuExperienceHost";
    private const string WindowClass = "Windows.UI.Core.CoreWindow";
    private const string RecentListId = "RecentList";
    private const string RecommendedListId = "RecommendedList";
    private const string RecommendedItemPrefix = "RecommendedItemRoot";
    private const string RecentlyAddedSuffix = " 最近添加";
    private const string AllAppsNewSuffix = ", 新增";
    private const string StartSettings = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Start";
    private const string StartPolicies = @"Software\Policies\Microsoft\Windows\Explorer";
    private const int NameProperty = 30005;
    private const int AutomationIdProperty = 30011;
    private const int ListItem = 50007;
    private const int List = 50008;
    private const int Group = 50026;
    private const int Children = 2;
    private const int Descendants = 4;
    private const uint AutomationTimeoutMs = 250;
    private const int MaximumWindows = 8;
    private const int MaximumItems = 64;

    internal enum ReadStatus
    {
        UnverifiedLayout, Disabled, NoInteractiveUser, HostUnavailable, WindowUnavailable, ListUnavailable, Empty, Observed,
    }

    internal sealed record Snapshot(ReadStatus Status, IReadOnlyList<string> ApplicationIds, int ItemCount = 0);

    private readonly record struct HostWindow(nint Handle, uint ThreadId)
    {
        internal bool StillOwnedBy(uint processId) =>
            Win32Api.GetWindowThreadProcessId(Handle, out var currentProcessId) == ThreadId && currentProcessId == processId;
    }

    internal static Snapshot Read(CancellationToken token)
    {
        if (!OperatingSystem.IsWindows()) return new(ReadStatus.UnverifiedLayout, []);
        if (IsDisabled()) return new(ReadStatus.Disabled, []);

        token.ThrowIfCancellationRequested();
        using var currentProcess = Process.GetCurrentProcess();
        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User?.Value;
        var windowsPath = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (!Environment.UserInteractive || sid is null || windowsPath.Length == 0)
            return new(ReadStatus.NoInteractiveUser, []);

        var expectedPath = Path.Combine(windowsPath, "SystemApps",
            "Microsoft.Windows.StartMenuExperienceHost_cw5n1h2txyewy", HostName + ".exe");
        var sessionId = currentProcess.SessionId;
        var processId = FindHost(expectedPath, sid, sessionId, token);
        if (processId == 0) return new(ReadStatus.HostUnavailable, []);

        var windows = FindWindows(processId, token);
        if (windows.Count == 0) return new(ReadStatus.WindowUnavailable, []);
        if (windows.Count > MaximumWindows) return new(ReadStatus.UnverifiedLayout, []);

        // UIA pointers and their MTA never leave this worker.
        Check(CoInitializeEx(0, 0));
        nint automation = 0, recentListCondition = 0, recommendedListCondition = 0, eitherListCondition = 0, controlViewCondition = 0;
        try
        {
            var clsid = new Guid("e22ad333-b25f-460c-83d0-0581107395c9"); // CUIAutomation8
            var iid = new Guid("34723aff-0c9d-49d0-9896-7ab52df8cd8a"); // IUIAutomation2
            Check(CoCreateInstance(ref clsid, 0, 1, ref iid, out automation));
            RequirePointer(automation);
            // The vtable slots are the same IUIAutomation2 contract used by StartButtonAutomationInterop.
            Check(Method<SetUInt>(automation, 61)(automation, AutomationTimeoutMs)); // put_ConnectionTimeout
            Check(Method<SetUInt>(automation, 63)(automation, AutomationTimeoutMs)); // put_TransactionTimeout
            var createPropertyCondition = Method<CreatePropertyCondition>(automation, 23);
            Check(createPropertyCondition(automation, AutomationIdProperty, RecentListId, out recentListCondition));
            RequirePointer(recentListCondition);
            // The recommended list needs the verified localized markers used to match each app.
            if (CultureInfo.CurrentUICulture.Name == "zh-CN")
            {
                Check(createPropertyCondition(automation, AutomationIdProperty, RecommendedListId, out recommendedListCondition));
                RequirePointer(recommendedListCondition);
                Check(Method<CreateOrCondition>(automation, 28)(automation, recentListCondition,
                    recommendedListCondition, out eitherListCondition));
                RequirePointer(eitherListCondition);
            }
            var listCondition = eitherListCondition != 0 ? eitherListCondition : recentListCondition;
            Check(Method<GetPointer>(automation, 18)(automation, out controlViewCondition)); // get_ControlViewCondition
            RequirePointer(controlViewCondition);

            Snapshot? snapshot = null;
            foreach (var window in windows)
            {
                token.ThrowIfCancellationRequested();
                var sample = ReadWindow(automation, window, processId, listCondition, controlViewCondition, token);
                if (sample.Status == ReadStatus.ListUnavailable) continue;
                if (snapshot is not null || sample.Status == ReadStatus.UnverifiedLayout)
                    return new(ReadStatus.UnverifiedLayout, []);
                snapshot = sample;
            }

            token.ThrowIfCancellationRequested();
            if (!IsExpectedHost(processId, expectedPath, sid, sessionId)) return new(ReadStatus.HostUnavailable, []);
            return IsDisabled() ? new(ReadStatus.Disabled, []) : snapshot ?? new(ReadStatus.ListUnavailable, []);
        }
        finally
        {
            Release(controlViewCondition);
            Release(eitherListCondition);
            Release(recommendedListCondition);
            Release(recentListCondition);
            Release(automation);
            CoUninitialize();
        }
    }

    private static Snapshot ReadWindow(nint automation, HostWindow window, uint processId, nint listCondition,
        nint controlViewCondition, CancellationToken token)
    {
        if (!window.StillOwnedBy(processId)) return new(ReadStatus.HostUnavailable, []);
        nint root = 0, groups = 0, recent = 0, elements = 0;
        try
        {
            Check(Method<ElementFromHandle>(automation, 6)(automation, window.Handle, out root));
            RequirePointer(root);
            if (ReadInt(root, 20) != processId) return new(ReadStatus.UnverifiedLayout, []); // CurrentProcessId
            Check(Method<FindAll>(root, 6)(root, Descendants, listCondition, out groups));
            RequirePointer(groups);
            var groupCount = ReadInt(groups, 3); // IUIAutomationElementArray.Length
            if (groupCount == 0) return new(ReadStatus.ListUnavailable, []);
            if (groupCount != 1) return new(ReadStatus.UnverifiedLayout, []);
            Check(Method<ArrayElement>(groups, 4)(groups, 0, out recent));
            RequirePointer(recent);
            var listId = ReadString(recent, 29); // CurrentAutomationId
            var listType = ReadInt(recent, 21); // CurrentControlType
            var recommendations = listId == RecommendedListId && listType == List;
            if (ReadInt(recent, 20) != processId || (!recommendations && (listId != RecentListId || listType != Group)))
                return new(ReadStatus.UnverifiedLayout, []);

            token.ThrowIfCancellationRequested();
            Check(Method<FindAll>(recent, 6)(recent, Children, controlViewCondition, out elements));
            RequirePointer(elements);
            var count = ReadInt(elements, 3);
            if (count is < 0 or > MaximumItems) return new(ReadStatus.UnverifiedLayout, []);
            var ids = new List<string>(count);
            for (var index = 0; index < count; index++)
            {
                token.ThrowIfCancellationRequested();
                nint element = 0;
                try
                {
                    Check(Method<ArrayElement>(elements, 4)(elements, index, out element));
                    RequirePointer(element);
                    // A non-item child can be an expander. Do not invoke it or call a potentially partial list complete.
                    if (ReadInt(element, 20) != processId || ReadInt(element, 21) != ListItem)
                        return new(ReadStatus.UnverifiedLayout, []);
                    var automationId = ReadString(element, 29); // CurrentAutomationId
                    if (recommendations && automationId != RecommendedItemPrefix + index.ToString(CultureInfo.InvariantCulture))
                        return new(ReadStatus.UnverifiedLayout, []);
                    var id = recommendations
                        ? ReadRecommendedApplicationId(automation, root, element, processId, token)
                        : ApplicationId(automationId);
                    if (id is not null) ids.Add(id);
                }
                finally { Release(element); }
            }
            if (!window.StillOwnedBy(processId)) return new(ReadStatus.HostUnavailable, []);
            return count == 0 ? new(ReadStatus.Empty, []) : new(ReadStatus.Observed, ids.AsReadOnly(), count);
        }
        finally
        {
            Release(elements);
            Release(recent);
            Release(groups);
            Release(root);
        }
    }

    private static string? ReadRecommendedApplicationId(nint automation, nint root, nint element,
        uint processId, CancellationToken token)
    {
        // The recommendation exposes its position and localized status. All Apps
        // exposes the same new app's AUMID, independently of recommendation order.
        var name = ReadString(element, 23); // CurrentName
        if (name.Length <= RecentlyAddedSuffix.Length || name.Length > 512 ||
            !name.EndsWith(RecentlyAddedSuffix, StringComparison.Ordinal) ||
            name.Any(char.IsControl)) return null;
        var allAppsName = name[..^RecentlyAddedSuffix.Length] + AllAppsNewSuffix;
        nint condition = 0, matches = 0;
        try
        {
            Check(Method<CreatePropertyCondition>(automation, 23)(automation, NameProperty, allAppsName, out condition));
            RequirePointer(condition);
            Check(Method<FindAll>(root, 6)(root, Descendants, condition, out matches));
            RequirePointer(matches);
            var count = ReadInt(matches, 3);
            if (count is < 1 or > MaximumItems) return null;
            string? identity = null;
            for (var index = 0; index < count; index++)
            {
                token.ThrowIfCancellationRequested();
                nint item = 0;
                try
                {
                    Check(Method<ArrayElement>(matches, 4)(matches, index, out item));
                    RequirePointer(item);
                    if (ReadInt(item, 20) != processId || ReadInt(item, 21) != ListItem ||
                        ReadString(item, 30) != "GridViewItem" || // CurrentClassName
                        ApplicationId(ReadString(item, 29)) is not { } id) continue;
                    if (identity is not null && !identity.Equals(id, StringComparison.OrdinalIgnoreCase)) return null;
                    identity = id;
                }
                finally { Release(item); }
            }
            return identity;
        }
        finally
        {
            Release(matches);
            Release(condition);
        }
    }

    private static string? ApplicationId(string automationId) =>
        automationId.Length is > 2 and <= 1024 &&
        (automationId.StartsWith("P~", StringComparison.Ordinal) || automationId.StartsWith("W~", StringComparison.Ordinal)) &&
        !automationId.Any(char.IsControl) ? automationId[2..] : null;

    private static uint FindHost(string expectedPath, string sid, int sessionId, CancellationToken token)
    {
        uint matched = 0;
        var processes = Process.GetProcessesByName(HostName);
        try
        {
            foreach (var process in processes)
            {
                token.ThrowIfCancellationRequested();
                var processId = (uint)process.Id;
                if (!IsExpectedHost(processId, expectedPath, sid, sessionId)) continue;
                if (matched != 0) return 0;
                matched = processId;
            }
            return matched;
        }
        finally
        {
            foreach (var process in processes) process.Dispose();
        }
    }

    private static bool IsExpectedHost(uint processId, string expectedPath, string sid, int sessionId) =>
        ShellProcessIdentity.Read(processId) is { } host && host.SessionId == sessionId && host.UserSid == sid &&
        string.Equals(host.ImagePath, expectedPath, StringComparison.OrdinalIgnoreCase);

    private static List<HostWindow> FindWindows(uint processId, CancellationToken token)
    {
        var windows = new List<HostWindow>();
        // EnumWindows omits the Start host's app-container window.
        nint window = 0;
        while ((window = FindWindowExW(0, window, WindowClass, null)) != 0)
        {
            token.ThrowIfCancellationRequested();
            var threadId = Win32Api.GetWindowThreadProcessId(window, out var owner);
            if (owner != processId || threadId == 0) continue;
            windows.Add(new(window, threadId));
            if (windows.Count > MaximumWindows) break;
        }
        return windows;
    }

    private static bool IsDisabled() =>
        Registry.GetValue(StartSettings, "ShowRecentList", null) is 0 ||
        Registry.GetValue(@"HKEY_CURRENT_USER\" + StartPolicies, "HideRecentlyAddedApps", null) is 1 ||
        Registry.GetValue(@"HKEY_LOCAL_MACHINE\" + StartPolicies, "HideRecentlyAddedApps", null) is 1;

    private static int ReadInt(nint instance, int slot)
    {
        Check(Method<GetInt>(instance, slot)(instance, out var value));
        return value;
    }

    private static string ReadString(nint element, int slot)
    {
        nint value = 0;
        try
        {
            Check(Method<GetPointer>(element, slot)(element, out value));
            return value == 0 ? string.Empty : Marshal.PtrToStringBSTR(value);
        }
        finally { if (value != 0) Marshal.FreeBSTR(value); }
    }

    private static T Method<T>(nint instance, int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * nint.Size));

    private static void Check(int result)
    {
        if (result < 0) Marshal.ThrowExceptionForHR(result);
    }

    private static void RequirePointer(nint instance)
    {
        if (instance == 0) throw new IOException("UI Automation did not return the requested object.");
    }

    private static void Release(nint instance)
    {
        if (instance != 0) Marshal.Release(instance);
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SetUInt(nint self, uint value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetPointer(nint self, out nint value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetInt(nint self, out int value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreatePropertyCondition(nint self,
        int propertyId, [MarshalAs(UnmanagedType.Struct)] object value, out nint condition);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateOrCondition(nint self,
        nint first, nint second, out nint condition);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ElementFromHandle(nint self, nint window, out nint element);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int FindAll(nint self, int scope, nint condition, out nint elements);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ArrayElement(nint self, int index, out nint element);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint FindWindowExW(nint parent, nint childAfter, string className, string? title);
    [DllImport("ole32.dll")] private static extern int CoInitializeEx(nint reserved, uint coInit);
    [DllImport("ole32.dll")] private static extern void CoUninitialize();
    [DllImport("ole32.dll")] private static extern int CoCreateInstance(ref Guid clsid, nint outer, uint context, ref Guid iid, out nint instance);
}
