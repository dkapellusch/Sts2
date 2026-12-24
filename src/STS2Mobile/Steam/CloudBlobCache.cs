using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace STS2Mobile.Steam;

// Downloaded cloud files kept on disk until they are applied, named after their
// version. Lets the launcher download while the player is still looking at it,
// and an interrupted first sync continue where it stopped.
public class CloudBlobCache
{
    private readonly string _dir;

    public CloudBlobCache(string dir)
    {
        _dir = dir;
    }

    public byte[] Get(CloudFile file)
    {
        try
        {
            var path = PathOf(file);
            if (!File.Exists(path))
                return null;
            var content = File.ReadAllBytes(path);
            return Matches(file, content) ? content : null;
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[Cloud] Cached {file.Path} unreadable: {ex.Message}");
            return null;
        }
    }

    public void Put(CloudFile file, byte[] content)
    {
        // The file changed after it was listed. Fine to use once, not to keep.
        if (!Matches(file, content))
            return;
        try
        {
            Directory.CreateDirectory(_dir);
            var path = PathOf(file);
            var partial = $"{path}.{Guid.NewGuid():N}.tmp";
            File.WriteAllBytes(partial, content);
            File.Move(partial, path, overwrite: true);
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[Cloud] Could not cache {file.Path}: {ex.Message}");
        }
    }

    // Deletes everything that is not one of the given files.
    public void Prune(IEnumerable<CloudFile> keep)
    {
        try
        {
            if (!Directory.Exists(_dir))
                return;
            var names = keep.Select(PathOf).ToHashSet();
            foreach (var path in Directory.GetFiles(_dir))
                if (!names.Contains(path))
                    File.Delete(path);
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[Cloud] Cache cleanup failed: {ex.Message}");
        }
    }

    // Without a SHA the name must also cover the path: two files can share a
    // size and a timestamp.
    private string PathOf(CloudFile file) =>
        Path.Combine(
            _dir,
            file.Sha
                ?? Convert.ToHexString(
                    SHA256.HashData(Encoding.UTF8.GetBytes($"{file.Path}|{file.Version}"))
                )
        );

    private static bool Matches(CloudFile file, byte[] content) =>
        file.Sha == null || file.Sha == CloudFileCache.ShaOf(content);
}
