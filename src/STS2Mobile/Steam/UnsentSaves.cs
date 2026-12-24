using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace STS2Mobile.Steam;

// Remembers on disk which uploads and deletes have not reached Steam, so they
// survive Android killing the app. Content is not stored: the local save file
// has it.
public class UnsentSaves
{
    public const string NotInCloud = "none";

    public class Entry
    {
        public bool Delete { get; set; }

        // Checksum of the content that was to be uploaded.
        public string Sha { get; set; }

        // Checksum of the last upload Steam was asked to accept and did not confirm.
        public string Begun { get; set; }

        // The player deleted the file before this content was written.
        public bool StartedOver { get; set; }

        // Cloud versions this change may replace: what the cloud had before,
        // and anything we were in the middle of sending. If the cloud holds
        // something else by now, another device saved in between. NotInCloud
        // stands for the file not existing.
        public List<string> Replaces { get; set; } = new();
    }

    public class Document
    {
        public string Account { get; set; }
        public Dictionary<string, Entry> Files { get; set; } = new();

        // An upload batch that was begun but not completed; 0 if none.
        public ulong OpenBatch { get; set; }
    }

    // Exists while transfers are running or waiting. UploadJobService watches it.
    public const string MarkerName = "cloud_uploading";

    private readonly string _path;
    private readonly string _markerPath;
    private readonly string _account;

    public UnsentSaves(string dir, string account)
    {
        _path = Path.Combine(dir, "cloud_unsent.json");
        _markerPath = Path.Combine(dir, MarkerName);
        _account = account;
    }

    public Document Load()
    {
        try
        {
            if (File.Exists(_path))
            {
                var document = JsonSerializer.Deserialize<Document>(File.ReadAllText(_path));
                if (document?.Account == _account && document.Files != null)
                    return document;
            }
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[Cloud] List of unsent saves unreadable: {ex.Message}");
        }
        return new();
    }

    public void Mark(bool uploading)
    {
        try
        {
            if (uploading)
                File.WriteAllText(_markerPath, "");
            else
                File.Delete(_markerPath);
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[Cloud] Upload marker: {ex.Message}");
        }
    }

    public void Save(Dictionary<string, Entry> files, ulong openBatch)
    {
        try
        {
            if (files.Count == 0 && openBatch == 0)
                File.Delete(_path);
            else
            {
                var partial = _path + ".tmp";
                File.WriteAllText(
                    partial,
                    JsonSerializer.Serialize(
                        new Document
                        {
                            Account = _account,
                            Files = files,
                            OpenBatch = openBatch,
                        }
                    )
                );
                File.Move(partial, _path, overwrite: true);
            }
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[Cloud] Could not record unsent saves: {ex.Message}");
        }
    }
}
