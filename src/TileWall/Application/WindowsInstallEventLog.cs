using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Xml.Linq;
using Microsoft.Win32.SafeHandles;

namespace TileWall.ApplicationModel;

internal sealed record WindowsInstallEvent(int Id, long RecordId, DateTimeOffset CompletedAt, Guid? ActivityId,
    string? UserId, IReadOnlyList<string> Values, IReadOnlyDictionary<string, string> Fields)
{
    internal string? Binary { get; init; }
}

internal static class WindowsInstallEventLog
{
    private const uint QueryChannelPath = 1;
    private const uint QueryReverseDirection = 0x200;
    private const uint RenderEventXml = 1;
    private const int InsufficientBuffer = 122;
    private const int MoreData = 234;
    private const int NoMoreItems = 259;
    private const int MaximumEvents = 4096;
    private const int MaximumXmlBytes = 128 * 1024;
    private static readonly XNamespace EventNamespace = "http://schemas.microsoft.com/win/2004/08/events/event";

    internal static string TimeRange(DateTimeOffset since, DateTimeOffset through) =>
        FormattableString.Invariant($"TimeCreated[@SystemTime >= '{since.UtcDateTime:O}' and @SystemTime <= '{through.UtcDateTime:O}']");

    /// <summary>Reads a filtered local event channel newest first on the current background thread.</summary>
    internal static IReadOnlyList<WindowsInstallEvent> Read(string channel, string xpath, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var query = EvtQuery(0, channel, xpath, QueryChannelPath | QueryReverseDirection);
        if (query.IsInvalid) throw new Win32Exception(Marshal.GetLastPInvokeError());

        var events = new List<WindowsInstallEvent>();
        var handles = new nint[16];
        var examined = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var found = EvtNext(query, (uint)handles.Length, handles, 500, 0, out var count);
            var error = found ? 0 : Marshal.GetLastPInvokeError();
            try
            {
                if (!found)
                {
                    if (error == NoMoreItems) return events;
                    throw new Win32Exception(error);
                }
                if (count == 0) return events;
                if ((examined += (int)count) > MaximumEvents) throw new Win32Exception(MoreData);
                for (var i = 0; i < count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    if (Parse(RenderXml(handles[i])) is { } entry) events.Add(entry);
                }
            }
            finally
            {
                for (var i = 0; i < count; i++) EvtClose(handles[i]);
            }
        }
    }

    private static string? RenderXml(nint handle)
    {
        _ = EvtRender(0, handle, RenderEventXml, 0, 0, out var required, out _);
        var error = Marshal.GetLastPInvokeError();
        if (error != InsufficientBuffer) throw new Win32Exception(error);
        if (required > MaximumXmlBytes) return null;
        var buffer = Marshal.AllocHGlobal((int)required);
        try
        {
            if (!EvtRender(0, handle, RenderEventXml, required, buffer, out _, out _))
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            return Marshal.PtrToStringUni(buffer);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static WindowsInstallEvent? Parse(string? xml)
    {
        if (xml is null) return null;
        XElement root;
        try { root = XElement.Parse(xml); }
        catch (System.Xml.XmlException) { return null; }
        var system = root.Element(EventNamespace + "System");
        if (system is null || !int.TryParse(system.Element(EventNamespace + "EventID")?.Value,
                NumberStyles.None, CultureInfo.InvariantCulture, out var id) ||
            !long.TryParse(system.Element(EventNamespace + "EventRecordID")?.Value,
                NumberStyles.None, CultureInfo.InvariantCulture, out var recordId) ||
            !DateTimeOffset.TryParse(system.Element(EventNamespace + "TimeCreated")?.Attribute("SystemTime")?.Value,
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var time))
            return null;

        var activity = system.Element(EventNamespace + "Correlation")?.Attribute("ActivityID")?.Value;
        var user = system.Element(EventNamespace + "Security")?.Attribute("UserID")?.Value;
        var data = root.Element(EventNamespace + "EventData");
        var values = new List<string>();
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var field in data?.Elements(EventNamespace + "Data") ?? [])
        {
            values.Add(field.Value);
            if (field.Attribute("Name") is { Value.Length: > 0 } name) fields.TryAdd(name.Value, field.Value);
        }
        return new(id, recordId, time, Guid.TryParse(activity, out var activityId) ? activityId : null, user, values, fields)
        {
            Binary = data?.Element(EventNamespace + "Binary")?.Value,
        };
    }

    [DllImport("wevtapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern EventQueryHandle EvtQuery(nint session, string path, string query, uint flags);

    [DllImport("wevtapi.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EvtNext(EventQueryHandle query, uint capacity, [Out] nint[] events,
        uint timeout, uint flags, out uint returned);

    [DllImport("wevtapi.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EvtRender(nint context, nint fragment, uint flags, uint size, nint buffer,
        out uint used, out uint propertyCount);

    [DllImport("wevtapi.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EvtClose(nint handle);

    private sealed class EventQueryHandle() : SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle() => EvtClose(handle);
    }
}
