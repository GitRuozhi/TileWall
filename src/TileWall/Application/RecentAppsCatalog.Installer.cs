using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using TileWall.Core.Configuration;
using TileWall.Core.Import;
using TileWall.Core.Storage;
using TileWall.Shell.Interop;

namespace TileWall.ApplicationModel;

internal sealed partial class RecentAppsCatalog
{
    private const int InstallStateLocal = 3;
    private const int InstallStateMoreData = -3;
    private const uint ErrorMoreData = 234;

    private void ReadShortcutOwners(IReadOnlyList<StartMenuCachedSource> shortcuts, CancellationToken token)
    {
        var pending = shortcuts.Where(source => source.MsiAdvertised &&
            (!_shortcutOwners.TryGetValue(source.Candidate.SourceKey, out var prior) ||
             prior.Sha256 != source.SourceSha256)).ToArray();
        if (pending.Length == 0) return;

        // MsiGetShortcutTargetW resolves advertised Shell links on an STA.
        var owners = ShellItemCatalog.InStaApartment(() => pending.Select(source =>
        {
            token.ThrowIfCancellationRequested();
            return (source.Candidate.SourceKey, Owner: ReadShortcutOwner(source));
        }).ToArray());
        foreach (var (key, owner) in owners)
        {
            if (owner is not null) _shortcutOwners[key] = owner;
            else _shortcutOwners.Remove(key);
        }
    }

    private static ShortcutOwnership? ReadShortcutOwner(StartMenuCachedSource source)
    {
        var candidate = source.Candidate;
        if (candidate.RootPath is not { } root || !StartMenuSourceCache.Within(root, candidate.FullPath)) return null;
        try
        {
            var paths = new WallStoragePaths(new LocalFileStore(), root);
            paths.Guard(candidate.FullPath);
            using var link = new FileStream(candidate.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (link.Length is < 76 or > StartMenuSourceCache.MaximumSourceBytes) return null;
            if (!IdentityComparer.Equals(Convert.ToHexString(SHA256.HashData(link)), source.SourceSha256)) return null;
            var product = new StringBuilder(39);
            var component = new StringBuilder(39);
            paths.Guard(candidate.FullPath);
            if (MsiGetShortcutTargetW(candidate.FullPath, product, 0, component) != 0 ||
                !Guid.TryParse(product.ToString(), out var productCode) || !Guid.TryParse(component.ToString(), out var componentCode))
                return null;
            paths.Guard(candidate.FullPath);
            var target = new StringBuilder(1024);
            var length = (uint)target.Capacity;
            var state = MsiGetComponentPathW(productCode.ToString("B"), componentCode.ToString("B"), target, ref length);
            if (state == InstallStateMoreData && length < 32768)
            {
                target = new StringBuilder(checked((int)length + 1));
                length = (uint)target.Capacity;
                state = MsiGetComponentPathW(productCode.ToString("B"), componentCode.ToString("B"), target, ref length);
            }
            var executable = state == InstallStateLocal ? ExecutablePath(target.ToString()) : null;
            if (executable is not null && ObserveExecutable(executable) is null) executable = null;
            return new(source.SourceSha256, productCode, executable);
        }
        catch (Exception ex) when (SourceReadFailure(ex)) { return null; }
    }

    private static Guid? ReadUpgradeCode(Guid productCode)
    {
        const string localPackage = "LocalPackage";
        var package = new StringBuilder(1024);
        var length = (uint)package.Capacity;
        var result = MsiGetProductInfoW(productCode.ToString("B"), localPackage, package, ref length);
        if (result == ErrorMoreData && length < 32768)
        {
            package = new StringBuilder(checked((int)length + 1));
            length = (uint)package.Capacity;
            result = MsiGetProductInfoW(productCode.ToString("B"), localPackage, package, ref length);
        }
        if (result != 0 || LocalPath(package.ToString()) is not { } path ||
            !Path.GetExtension(path).Equals(".msi", StringComparison.OrdinalIgnoreCase)) return null;
        var installer = Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Installer");
        if (!StartMenuSourceCache.Within(installer, path)) return null;
        uint database = 0, view = 0, record = 0;
        try
        {
            var paths = new WallStoragePaths(new LocalFileStore(), installer);
            paths.Guard(path);
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            paths.Guard(path);
            if (MsiOpenDatabaseW(path, 0, out database) != 0 ||
                MsiDatabaseOpenViewW(database, "SELECT `Value` FROM `Property` WHERE `Property` = 'UpgradeCode'", out view) != 0 ||
                MsiViewExecute(view, 0) != 0 || MsiViewFetch(view, out record) != 0) return null;
            var value = new StringBuilder(39);
            var characters = (uint)value.Capacity;
            return MsiRecordGetStringW(record, 1, value, ref characters) == 0 && Guid.TryParse(value.ToString(), out var code)
                ? code : null;
        }
        catch (Exception ex) when (SourceReadFailure(ex)) { return null; }
        finally
        {
            if (record != 0) _ = MsiCloseHandle(record);
            if (view != 0) _ = MsiCloseHandle(view);
            if (database != 0) _ = MsiCloseHandle(database);
        }
    }

    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint MsiGetShortcutTargetW(string shortcut, StringBuilder product, nint feature, StringBuilder component);

    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MsiGetComponentPathW(string product, string component, StringBuilder path, ref uint length);

    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint MsiGetProductInfoW(string product, string property, StringBuilder value, ref uint length);

    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint MsiOpenDatabaseW(string path, nint mode, out uint database);

    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint MsiDatabaseOpenViewW(uint database, string sql, out uint view);

    [DllImport("msi.dll", ExactSpelling = true)]
    private static extern uint MsiViewExecute(uint view, uint record);

    [DllImport("msi.dll", ExactSpelling = true)]
    private static extern uint MsiViewFetch(uint view, out uint record);

    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint MsiRecordGetStringW(uint record, uint field, StringBuilder value, ref uint length);

    [DllImport("msi.dll", ExactSpelling = true)]
    private static extern uint MsiCloseHandle(uint handle);
}
