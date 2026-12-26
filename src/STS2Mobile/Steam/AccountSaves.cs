using System;
using System.IO;
using System.Linq;

namespace STS2Mobile.Steam;

// The game keeps its saves in one folder, whoever is logged in, and the cloud
// sync keeps the save that got further. Without this, one player's progress
// would end up in the Steam Cloud of the next player to log in on the device.
// Must not use game types: it also runs before the game is downloaded.
public class AccountSaves
{
    // Belongs to the device, not to the player.
    private const string SettingsName = "settings.save";
    private const string UnsentName = "cloud_unsent.json";

    private readonly string _saves;
    private readonly string _stored;
    private readonly string _ownerPath;
    private readonly string _unsentPath;

    // dataDir: private app storage. savesDir: the folder the game uses.
    public AccountSaves(string dataDir, string savesDir)
    {
        _saves = savesDir;
        _stored = Path.Combine(dataDir, "account_saves");
        _ownerPath = Path.Combine(dataDir, "saves_account");
        _unsentPath = Path.Combine(dataDir, UnsentName);
    }

    // Makes the game's folder hold this account's saves and stores those of the
    // account before it. Folders are only renamed, and calling this again after
    // an interruption or a failure finishes the job, or undoes it if called with
    // the account before. Saves without a known owner are taken to be this
    // account's.
    public void SwitchTo(string account)
    {
        account = account.ToLowerInvariant();
        var owner = File.Exists(_ownerPath) ? File.ReadAllText(_ownerPath).Trim() : "";

        if (owner != account)
        {
            // Everything that needs space comes before the first rename.
            var partial = _ownerPath + ".tmp";
            File.WriteAllText(partial, account);
            if (owner != "" && HasSaves())
            {
                PatchHelper.Log("[Launcher] Another account: storing the saves of the last one");
                Directory.CreateDirectory(FolderOf(account));
                CopySettings(FolderOf(account));
                Store(FolderOf(owner));
            }
            File.Move(partial, _ownerPath, overwrite: true);
        }
        if (Directory.Exists(FolderOf(account)) && !HasSaves())
        {
            PatchHelper.Log("[Launcher] Restoring the saves of this account");
            Restore(FolderOf(account));
        }

        var unsent = Path.Combine(_saves, UnsentName);
        if (File.Exists(unsent))
            File.Move(unsent, _unsentPath, overwrite: true);
    }

    private string FolderOf(string account) =>
        Path.Combine(_stored, Uri.EscapeDataString(account));

    private void Store(string folder)
    {
        if (File.Exists(_unsentPath))
            File.Move(_unsentPath, Path.Combine(_saves, UnsentName), overwrite: true);
        if (Directory.Exists(folder))
            Directory.Move(folder, $"{folder} {DateTime.UtcNow.Ticks}");
        Directory.Move(_saves, folder);
    }

    private void Restore(string folder)
    {
        if (Directory.Exists(_saves))
        {
            try
            {
                CopySettings(folder);
            }
            catch (IOException ex)
            {
                PatchHelper.Log($"[Launcher] Settings not kept: {ex.Message}");
            }
            Directory.Delete(_saves, recursive: true);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(_saves));
        Directory.Move(folder, _saves);
    }

    private void CopySettings(string folder)
    {
        var settings = Path.Combine(_saves, SettingsName);
        if (File.Exists(settings))
            File.Copy(settings, Path.Combine(folder, SettingsName), overwrite: true);
    }

    // The game creates its settings, and empty folders, before anyone logs in.
    private bool HasSaves() =>
        Directory.Exists(_saves)
        && Directory
            .EnumerateFiles(_saves, "*", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(_saves, file))
            .Any(file => file.Contains(Path.DirectorySeparatorChar) || file.StartsWith("profile"));
}
