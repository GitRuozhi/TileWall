using System.Diagnostics.CodeAnalysis;
using TileWall.Core.Shell;

namespace TileWall.ApplicationModel;

internal sealed record StartupIntent(bool Background, ExplorerAddMessage? Add)
{
    public bool NotificationActivation { get; init; }
    public LaunchCommand? Launch { get; init; }

    public static bool TryParse(string[] arguments, bool startupTask, [NotNullWhen(true)] out StartupIntent? intent, out string? error)
    {
        intent = null;
        error = null;
        var launchArguments = new List<string>(arguments.Length);
        for (var i = 0; i < arguments.Length; i++)
        {
            var argument = arguments[i];
            if (argument.Equals("--test-root", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= arguments.Length || !Path.IsPathFullyQualified(arguments[++i]))
                {
                    error = "--test-root requires an absolute directory path.";
                    return false;
                }
                continue;
            }
            if (!argument.Equals("--trace-input", StringComparison.OrdinalIgnoreCase))
                launchArguments.Add(argument);
        }

        if (launchArguments.Exists(value => value.Equals(ExplorerAddCommandLine.AddArgument, StringComparison.OrdinalIgnoreCase)))
            return TryParseExplorerAdd(launchArguments, startupTask, out intent, out error);

        if (launchArguments.Count == 0)
        {
            intent = new(startupTask, null);
            return true;
        }
        if (launchArguments.Count == 1 &&
            launchArguments[0].Equals("--background", StringComparison.OrdinalIgnoreCase))
        {
            // V1.72 renamed the tray switch. Keep the previously registered login
            // command working so an upgraded build can start once and repair the Run value.
            intent = new(true, null);
            return true;
        }
        if (!LaunchCommand.TryParse(launchArguments, out var launch, out error)) return false;

        intent = new(startupTask || launch.Action == LaunchAction.Background, null) { Launch = launch };
        return true;
    }

    private static bool TryParseExplorerAdd(
        IReadOnlyList<string> arguments, bool startupTask, [NotNullWhen(true)] out StartupIntent? intent, out string? error)
    {
        intent = null;
        error = null;
        var background = startupTask;
        var adding = false;
        var truncated = false;
        var paths = new List<string>();
        var characters = 0;
        foreach (var value in arguments)
        {
            if (value.Equals("--background", StringComparison.OrdinalIgnoreCase)) { background = true; continue; }
            if (value.Equals(ExplorerAddCommandLine.AddArgument, StringComparison.OrdinalIgnoreCase)) { adding = true; continue; }
            if (value.Equals(ExplorerAddCommandLine.TruncatedMarker, StringComparison.OrdinalIgnoreCase)) { truncated = true; continue; }
            if (!adding || value.StartsWith('-') || value.Equals("import", StringComparison.OrdinalIgnoreCase) ||
                value.Equals("export", StringComparison.OrdinalIgnoreCase))
            {
                error = $"'{value}' cannot be combined with {ExplorerAddCommandLine.AddArgument}.";
                return false;
            }
            if (paths.Count >= 256 || characters + value.Length > ExplorerAddCommandLine.MaxArgumentsLength)
            { truncated = true; continue; }
            if (!Path.IsPathFullyQualified(value) || !ExplorerAddPayload.IsAddableExistingPath(value)) { truncated = true; continue; }
            paths.Add(Path.GetFullPath(value));
            characters += value.Length;
        }
        intent = new(background, new ExplorerAddMessage(paths, truncated));
        return true;
    }

#if TILEWALL_PACKAGED
    internal static string[] ReadLaunchArguments(string arguments)
    {
        // A dummy executable gives ordinary activation payloads normal Windows quoting.
        // App execution aliases can include the invoked tilewall.exe as the first token.
        var native = CommandLineToArgvW("TileWall.exe " + arguments, out var count);
        if (native == IntPtr.Zero)
            throw new System.ComponentModel.Win32Exception(System.Runtime.InteropServices.Marshal.GetLastWin32Error());
        try
        {
            var result = new string[Math.Max(0, count - 1)];
            for (var i = 1; i < count; i++)
                result[i - 1] = System.Runtime.InteropServices.Marshal.PtrToStringUni(
                    System.Runtime.InteropServices.Marshal.ReadIntPtr(native, i * IntPtr.Size)) ?? string.Empty;
            return result is [var first, ..] &&
                Path.GetFileName(first).Equals("TileWall.exe", StringComparison.OrdinalIgnoreCase)
                ? result[1..] : result;
        }
        finally { LocalFree(native); }
    }

    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode,
        ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr CommandLineToArgvW(string commandLine, out int count);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr LocalFree(IntPtr memory);
#endif
}
