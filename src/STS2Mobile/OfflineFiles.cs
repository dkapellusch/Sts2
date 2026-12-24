using System;
using System.IO;
using System.Threading.Tasks;
using Godot;
using STS2Mobile.Steam;

namespace STS2Mobile;

// Offline-mode source: lets users copy game files from a PC install into
// /storage/emulated/0/StS2LauncherMM/, then move them into the app's data
// directory without ever signing into Steam. Mirrors the file layout
// DepotDownloader produces and applies the same PCK Sentry-removal patch.
public static class OfflineFiles
{
    public record CopyProgress(string CurrentFile, long CopiedBytes, long TotalBytes)
    {
        public float Percentage => TotalBytes > 0 ? (float)CopiedBytes * 100f / TotalBytes : 0f;
    }

    // True if the offline source files exist on shared storage. Returns false
    // when storage permission hasn't been granted (the existence checks fail).
    public static bool IsSourceAvailable()
    {
        try
        {
            return File.Exists(AppPaths.ExternalPckPath)
                && Directory.Exists(AppPaths.ExternalGameDataDir);
        }
        catch
        {
            return false;
        }
    }

    // Copies the pck + Windows game-data directory into {dataDir}/game/, then
    // applies the same Sentry-removal patch DepotDownloader runs after Steam
    // downloads. Reports per-file progress through the supplied callback.
    public static async Task CopyToGameDirAsync(string dataDir, IProgress<CopyProgress> progress)
    {
        var gameDir = Path.Combine(dataDir, "game");
        Directory.CreateDirectory(gameDir);

        var destPck = Path.Combine(gameDir, "SlayTheSpire2.pck");
        var destDataDir = Path.Combine(gameDir, "data_sts2_windows_x86_64");

        long totalBytes = new FileInfo(AppPaths.ExternalPckPath).Length;
        foreach (var f in Directory.EnumerateFiles(AppPaths.ExternalGameDataDir, "*", SearchOption.AllDirectories))
            totalBytes += new FileInfo(f).Length;

        long copied = 0;

        // Swap the pck in only once complete: a truncated one stops the app from starting.
        var partialPck = destPck + ".partial";
        copied = await CopyFileAsync(AppPaths.ExternalPckPath, partialPck, copied, totalBytes, progress);

        await CopyDirectoryAsync(AppPaths.ExternalGameDataDir, destDataDir, copied, totalBytes, progress);

        // Apply the same Sentry-removal patch DepotDownloader runs after Steam downloads
        // — without it the game can't autoload the missing Android-arm64 Sentry plugin.
        DepotDownloader.PatchGamePck(partialPck);
        File.Move(partialPck, destPck, overwrite: true);
    }

    private static async Task<long> CopyFileAsync(
        string src,
        string dest,
        long copied,
        long totalBytes,
        IProgress<CopyProgress> progress
    )
    {
        Directory.CreateDirectory(Path.GetDirectoryName(dest) ?? string.Empty);
        const int bufferSize = 1 << 20; // 1 MiB

        using var srcStream = new FileStream(src, FileMode.Open, System.IO.FileAccess.Read, FileShare.Read, bufferSize, useAsync: true);
        using var destStream = new FileStream(dest, FileMode.Create, System.IO.FileAccess.Write, FileShare.None, bufferSize, useAsync: true);

        var buffer = new byte[bufferSize];
        int read;
        var name = Path.GetFileName(src);
        while ((read = await srcStream.ReadAsync(buffer.AsMemory(0, bufferSize))) > 0)
        {
            await destStream.WriteAsync(buffer.AsMemory(0, read));
            copied += read;
            progress?.Report(new CopyProgress(name, copied, totalBytes));
        }
        return copied;
    }

    private static async Task<long> CopyDirectoryAsync(
        string srcDir,
        string destDir,
        long copied,
        long totalBytes,
        IProgress<CopyProgress> progress
    )
    {
        Directory.CreateDirectory(destDir);
        foreach (var entry in Directory.EnumerateFileSystemEntries(srcDir))
        {
            var name = Path.GetFileName(entry);
            var target = Path.Combine(destDir, name);
            if (Directory.Exists(entry))
                copied = await CopyDirectoryAsync(entry, target, copied, totalBytes, progress);
            else
                copied = await CopyFileAsync(entry, target, copied, totalBytes, progress);
        }
        return copied;
    }
}
