namespace TileWall.Core.Settings;

/// <summary>Current HKCU Run policy, with the registry access supplied by the Windows adapter.</summary>
public sealed record RunLoginState(bool? Enabled, string? Error = null);

public sealed class RunLoginStartup(IRunKeyValueStore store)
{
    public RunLoginState Read()
    {
        try { return new(store.Read() is not null); }
        catch (Exception ex) { return new(null, ex.Message); }
    }

    public RunLoginState Set(bool enabled, string executablePath, string? testRoot = null)
    {
        try
        {
            if (enabled)
            {
                ArgumentException.ThrowIfNullOrEmpty(executablePath);
                var command = $"\"{executablePath}\" --tray";
                if (testRoot is not null) command += $" --test-root \"{testRoot}\"";
                store.Write(command);
            }
            else store.Delete();

            var actual = Read();
            return actual.Enabled == enabled ? actual : actual with
            { Error = actual.Error ?? "Run value did not match the requested state." };
        }
        catch (Exception ex)
        {
            var actual = Read();
            return actual with { Error = ex.Message };
        }
    }

    /// <summary>
    /// V1.72 replaced the tray switch with --tray but login startup still wrote the
    /// removed --background form. Rewrite one matching legacy value so the next
    /// sign-in runs the current executable.
    /// </summary>
    public RunLoginState RepairLegacyBackgroundCommand(string executablePath)
    {
        try
        {
            var current = store.Read();
            if (current is null || !TryRepairLegacyCommand(current, executablePath, out var repaired))
                return new(current is not null);
            store.Write(repaired);
            return Read();
        }
        catch (Exception ex) { return new(null, ex.Message); }
    }

    private static bool TryRepairLegacyCommand(string value, string executablePath, out string repaired)
    {
        repaired = string.Empty;
        var prefix = $"\"{executablePath}\"";
        if (!value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        var rest = value[prefix.Length..];
        var index = rest.IndexOf("--background", StringComparison.OrdinalIgnoreCase);
        if (index < 0 || rest[..index].Trim().Length != 0) return false;
        var end = index + "--background".Length;
        if (end < rest.Length && !char.IsWhiteSpace(rest[end])) return false;
        repaired = prefix + rest[..index] + "--tray" + rest[end..];
        return true;
    }
}
