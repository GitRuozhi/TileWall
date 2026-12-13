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
        Usage: tilewall [--show | -t|--tray | -s|--settings | -i|--import | -e|--export] [options]

        Actions (choose one)
          --show                     Show or focus the wall (default; no short form)
          -t, --tray                 Start in the tray without showing the wall
          -s, --settings             Open Settings
          -i, --import               Open the Import page
          -e, --export               Open the Export page

        Options
          -m, --monitor <display>    Only with --show
                                     <n> | DISPLAY<n> | primary | cursor | all
          -l, --lan, --language <tag>
                                     system | 18 BCP-47 tags | 17 primary subtags
          --th, --theme <mode>       system | light | dark
          --mt, --material <mode>    acrylic | mica | solid | custom
          --bgc, --background-color <color>
                                     #RRGGBB or RRGGBB; only with --mt solid
          --bgi, --background-image <path>
                                     Single image file; only with --mt custom
          --bgo, --background-opacity <n>
                                     0-100
          --st, --style <mode>       win10 | win11

        Queries (must be alone)
          -h, --help
          -v, --version
          --lm, --list-monitors

        Language tags
          en-US zh-CN zh-TW ja-JP ko-KR de-DE fr-FR es-ES pt-BR
          ru-RU pl-PL it-IT tr-TR vi-VN id-ID th-TH ms-MY fil-PH
        Primary subtags
          en zh ja ko de fr es pt ru pl it tr vi id th ms fil

        Note: short options are lowercase; long names and fixed aliases are case-insensitive.

        Examples
          tilewall
          tilewall -m 2
          tilewall -t --th dark
          tilewall --mt solid --bgc '#84C1BB'
          tilewall --mt custom --bgi D:\pics\wall.png
          tilewall -l zh-CN
          tilewall --lm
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
            // Console.OutputEncoding can carry a UTF-8 preamble. Writing that preamble
            // makes every command-line response start with U+FEFF in a terminal.
            var encoding = redirected ? RedirectedEncoding :
                Console.OutputEncoding is UTF8Encoding ? new UTF8Encoding(encoderShouldEmitUTF8Identifier: false) :
                Console.OutputEncoding;
            using var writer = new StreamWriter(stream, encoding);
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
