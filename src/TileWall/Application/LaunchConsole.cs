using System.Runtime.InteropServices;
using System.Text;

namespace TileWall.ApplicationModel;

internal readonly record struct LaunchCommandResult(int Code, string? Message = null);

internal static class LaunchConsole
{
    private const uint StandardOutput = unchecked((uint)-11);
    private const uint StandardError = unchecked((uint)-12);
    private const uint ParentProcess = uint.MaxValue;
    private static readonly Encoding RedirectedEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    internal const string Help = """
        Usage: tilewall [action] [settings]

        Launch actions (choose one)
          tilewall                      Show or focus the wall
          --show                        Show or focus the wall
          --background, -b              Start in the background
          --settings, -s                Open Settings
          import, -i                    Open the Import page
          export, -e                    Open the Export page
          --monitor, -m <display>       Show on a display for this launch
            Use a number (2), a device name (DISPLAY2), primary, cursor, or all.
            May be used with --show or on its own.

        Persistent settings (may be combined)
          --theme <system|light|dark>   Set the theme
            --light, --dark
          --material <mica|acrylic>     Set the background material
            --mica, --acrylic
          --style <win10|win11>         Set the interface style
            -w10, -w11
          --language, --lang, -l <language>
            system, en-US, zh-CN, zh-TW, ja-JP, ko-KR, de-DE, fr-FR, es-ES, pt-BR, ru-RU
            pl-PL, it-IT, tr-TR, vi-VN, id-ID, th-TH, ms-MY, fil-PH
            en, zh, ja, ko, de, fr, es
          Settings are saved before the launch action. With only settings, the wall opens.

        Queries (run separately)
          --monitor list, -m list       List available displays
          --help, -h                    Show this help
          --version, -v                 Show the product version

        Examples
          tilewall -m 2
          tilewall --monitor all --dark --mica -w11
          tilewall -l zh -b
          tilewall import
        """;

    public static int Report(LaunchCommandResult result)
    {
        if (string.IsNullOrEmpty(result.Message)) return result.Code;

        var error = result.Code != 0;
        var output = GetStdHandle(StandardOutput);
        var standardError = GetStdHandle(StandardError);
        if (!IsValid(error ? standardError : output) && AttachConsole(ParentProcess))
        {
            // A GUI launch may already have a redirected stream. Keep it across the attach.
            if (IsValid(output)) _ = SetStdHandle(StandardOutput, output);
            if (IsValid(standardError)) _ = SetStdHandle(StandardError, standardError);
        }

        if (!IsValid(GetStdHandle(error ? StandardError : StandardOutput))) return result.Code;
        try
        {
            using var stream = error ? Console.OpenStandardError() : Console.OpenStandardOutput();
            var redirected = error ? Console.IsErrorRedirected : Console.IsOutputRedirected;
            using var writer = new StreamWriter(stream, redirected ? RedirectedEncoding : Console.OutputEncoding);
            writer.WriteLine(result.Message);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        return result.Code;
    }

    private static bool IsValid(nint handle) => handle != 0 && handle != -1;

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachConsole(uint processId);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint GetStdHandle(uint standardHandle);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetStdHandle(uint standardHandle, nint handle);
}
