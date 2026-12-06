using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MuseDesktop;

public enum FileChangeKind
{
    /// <summary>An existing file was overwritten or edited; <see cref="FileChange.Backup"/> holds the old bytes.</summary>
    Modified,

    /// <summary>A new file or folder appeared (files.write / files.copy / files.write vm_path).</summary>
    Created,

    /// <summary>A file or folder was moved from <see cref="FileChange.FromPath"/> to <see cref="FileChange.Path"/>.</summary>
    Renamed,

    /// <summary>An empty folder (tree) was created by files.mkdir.</summary>
    FolderCreated,

    /// <summary>Muse's earlier creation was undone: the item now sits in the checkpoint store.</summary>
    Deleted,

    /// <summary>Moved to the Recycle Bin by files.trash (restore it from the Recycle Bin).</summary>
    Trashed,
}

/// <summary>One change Muse made to local files through the device node.</summary>
public sealed class FileChange
{
    public string Id { get; set; } = "";
    public DateTimeOffset Time { get; set; }
    public string Command { get; set; } = "";
    public FileChangeKind Kind { get; set; }
    public string Path { get; set; } = "";
    public string? FromPath { get; set; }
    public bool IsDirectory { get; set; }

    /// <summary>Name of the backup inside the store's blobs folder (Modified / Deleted).</summary>
    public string? Backup { get; set; }

    public long Bytes { get; set; }
    public DateTime? LastWriteUtc { get; set; }
    public bool Undoable { get; set; } = true;
    public string? Note { get; set; }
    public DateTimeOffset? UndoneAt { get; set; }

    [JsonIgnore]
    public bool CanUndo => Undoable && UndoneAt is null;
}

/// <summary>
/// Checkpoints for local file changes made through the device node, like the checkpoints of a coding
/// agent: before files.write / edit / rename / copy / mkdir touch the disk, the old state is recorded
/// (and an overwritten file is copied into the store), so the user or Muse can undo it later. Every undo
/// records its own reverse change, so an undo can be undone too. Changes made by system.run /
/// system.run_shell are not tracked.
/// Layout: <c>%LocalAppData%\MuseDesktop\checkpoints\changes\&lt;id&gt;.json</c> and <c>blobs\&lt;id&gt;</c>.
/// </summary>
public sealed class FileCheckpointStore
{
    public const long DefaultMaxFileBytes = 100L * 1024 * 1024;
    public const long DefaultMaxTotalBytes = 2L * 1024 * 1024 * 1024;
    public const int MaxChanges = 2000;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly object _lock = new();
    private readonly string _changesDir;
    private readonly string _blobsDir;
    private readonly long _maxFileBytes;
    private readonly long _maxTotalBytes;

    public FileCheckpointStore(string root, long maxFileBytes = DefaultMaxFileBytes, long maxTotalBytes = DefaultMaxTotalBytes)
    {
        Root = root;
        _changesDir = System.IO.Path.Combine(root, "changes");
        _blobsDir = System.IO.Path.Combine(root, "blobs");
        _maxFileBytes = maxFileBytes;
        _maxTotalBytes = maxTotalBytes;
    }

    public string Root { get; }

    // ---------- Recording (call Before*, then Commit on success or Discard on failure) ----------

    /// <summary>Before writing or editing <paramref name="path"/>: backs up an existing file, else records a creation.</summary>
    public FileChange BeforeWrite(string command, string path)
    {
        var change = NewChange(command, FileChangeKind.Created, path);
        if (File.Exists(path))
        {
            change.Kind = FileChangeKind.Modified;
            CaptureBackup(change, path);
        }
        return change;
    }

    public FileChange BeforeRename(string command, string from, string to)
    {
        var change = NewChange(command, FileChangeKind.Renamed, to);
        change.FromPath = from;
        change.IsDirectory = Directory.Exists(from);
        return change;
    }

    public FileChange BeforeCopy(string command, string source, string destination)
    {
        var change = NewChange(command, FileChangeKind.Created, destination);
        change.IsDirectory = Directory.Exists(source);
        return change;
    }

    /// <summary>Records the highest folder files.mkdir will create, or null when the folder already exists.</summary>
    public FileChange? BeforeMkdir(string command, string path)
    {
        string full = System.IO.Path.GetFullPath(path);
        if (Directory.Exists(full)) return null;
        string top = full;
        string? parent = System.IO.Path.GetDirectoryName(top);
        while (parent is not null && !Directory.Exists(parent))
        {
            top = parent;
            parent = System.IO.Path.GetDirectoryName(top);
        }
        var change = NewChange(command, FileChangeKind.FolderCreated, top);
        change.IsDirectory = true;
        return change;
    }

    public FileChange RecordTrashed(string command, string path, bool isDirectory)
    {
        var change = NewChange(command, FileChangeKind.Trashed, path);
        change.IsDirectory = isDirectory;
        change.Undoable = false;
        change.Note = "已移到回收站，可在回收站中还原";
        Commit(change);
        return change;
    }

    public void Commit(FileChange change)
    {
        lock (_lock)
        {
            Directory.CreateDirectory(_changesDir);
            Save(change);
            Prune();
        }
    }

    /// <summary>The command failed: drop the backup taken for it.</summary>
    public void Discard(FileChange change)
    {
        if (change.Backup is null) return;
        try { DeleteBlob(change.Backup); } catch { }
    }

    // ---------- Reading ----------

    /// <summary>Most recent changes, newest first.</summary>
    public IReadOnlyList<FileChange> Recent(int count)
    {
        lock (_lock)
        {
            if (!Directory.Exists(_changesDir)) return Array.Empty<FileChange>();
            return Directory.EnumerateFiles(_changesDir, "*.json")
                .OrderByDescending(f => System.IO.Path.GetFileName(f), StringComparer.Ordinal)
                .Take(count)
                .Select(Load)
                .Where(c => c is not null)
                .Select(c => c!)
                .ToArray();
        }
    }

    public FileChange? Find(string id)
    {
        lock (_lock)
        {
            string file = System.IO.Path.Combine(_changesDir, SafeId(id) + ".json");
            return File.Exists(file) ? Load(file) : null;
        }
    }

    // ---------- Undo ----------

    /// <summary>
    /// Reverts one change and records the reverse change (returned), so the undo can itself be undone.
    /// Throws <see cref="NodeCommandException"/> when the disk no longer matches what the change left behind.
    /// </summary>
    public FileChange Undo(string id)
    {
        lock (_lock)
        {
            var change = Find(id) ?? throw new NodeCommandException("not_found", $"No recorded change {id}.");
            if (change.UndoneAt is not null) throw new NodeCommandException("already_undone", $"{id} was already undone.");
            if (!change.Undoable)
            {
                throw new NodeCommandException("not_undoable", $"{id} cannot be undone here: {change.Note ?? "no backup was kept"}.");
            }

            string command = "undo:" + change.Id;
            FileChange? reverse = change.Kind switch
            {
                FileChangeKind.Modified => UndoModified(change, command),
                FileChangeKind.Created => UndoCreated(change, command),
                FileChangeKind.Deleted => UndoDeleted(change, command),
                FileChangeKind.Renamed => UndoRenamed(change, command),
                FileChangeKind.FolderCreated => UndoFolderCreated(change),
                _ => throw new NodeCommandException("not_undoable", $"{change.Kind} changes cannot be undone here."),
            };

            change.UndoneAt = DateTimeOffset.Now;
            Save(change);
            if (reverse is not null)
            {
                Save(reverse);
                Prune();
            }
            return reverse ?? change;
        }
    }

    private FileChange UndoModified(FileChange change, string command)
    {
        string blob = BlobPath(change.Backup ?? throw new NodeCommandException("not_undoable", "The backup is missing."));
        if (!File.Exists(blob)) throw new NodeCommandException("backup_missing", $"The backup for {change.Id} was pruned.");
        if (Directory.Exists(change.Path))
        {
            throw new NodeCommandException("conflict", $"{change.Path} is now a folder; nothing was restored.");
        }

        var reverse = BeforeWrite(command, change.Path); // keeps the current content, so this undo can be undone
        string? dir = System.IO.Path.GetDirectoryName(change.Path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.Copy(blob, change.Path, overwrite: true);
        if (change.LastWriteUtc is { } stamp)
        {
            try { File.SetLastWriteTimeUtc(change.Path, stamp); } catch { }
        }
        return reverse;
    }

    private FileChange UndoCreated(FileChange change, string command)
    {
        bool exists = change.IsDirectory ? Directory.Exists(change.Path) : File.Exists(change.Path);
        if (!exists) throw new NodeCommandException("conflict", $"{change.Path} no longer exists; nothing to undo.");

        // Move the item into the store instead of deleting it, so undoing this undo brings it back.
        var reverse = NewChange(command, FileChangeKind.Deleted, change.Path);
        reverse.IsDirectory = change.IsDirectory;
        reverse.Backup = reverse.Id;
        Directory.CreateDirectory(_blobsDir);
        string target = BlobPath(reverse.Backup);
        if (change.IsDirectory)
        {
            MoveDirectory(change.Path, target);
            reverse.Bytes = DirectorySize(target);
        }
        else
        {
            reverse.Bytes = new FileInfo(change.Path).Length;
            reverse.LastWriteUtc = File.GetLastWriteTimeUtc(change.Path);
            File.Move(change.Path, target);
        }
        return reverse;
    }

    private FileChange UndoDeleted(FileChange change, string command)
    {
        string source = BlobPath(change.Backup ?? throw new NodeCommandException("not_undoable", "The stored item is missing."));
        bool stored = change.IsDirectory ? Directory.Exists(source) : File.Exists(source);
        if (!stored) throw new NodeCommandException("backup_missing", $"The stored copy for {change.Id} was pruned.");
        if (File.Exists(change.Path) || Directory.Exists(change.Path))
        {
            throw new NodeCommandException("conflict", $"{change.Path} exists again; nothing was restored.");
        }

        string? dir = System.IO.Path.GetDirectoryName(change.Path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        if (change.IsDirectory) MoveDirectory(source, change.Path);
        else File.Move(source, change.Path);

        var reverse = NewChange(command, FileChangeKind.Created, change.Path);
        reverse.IsDirectory = change.IsDirectory;
        return reverse;
    }

    private FileChange UndoRenamed(FileChange change, string command)
    {
        string from = change.FromPath ?? throw new NodeCommandException("not_undoable", "The original location is unknown.");
        bool exists = change.IsDirectory ? Directory.Exists(change.Path) : File.Exists(change.Path);
        if (!exists) throw new NodeCommandException("conflict", $"{change.Path} no longer exists; nothing was moved back.");
        if (File.Exists(from) || Directory.Exists(from))
        {
            throw new NodeCommandException("conflict", $"{from} is taken again; nothing was moved back.");
        }

        if (change.IsDirectory) MoveDirectory(change.Path, from);
        else File.Move(change.Path, from);

        var reverse = NewChange(command, FileChangeKind.Renamed, from);
        reverse.FromPath = change.Path;
        reverse.IsDirectory = change.IsDirectory;
        return reverse;
    }

    private static FileChange? UndoFolderCreated(FileChange change)
    {
        if (!Directory.Exists(change.Path)) throw new NodeCommandException("conflict", $"{change.Path} no longer exists.");
        if (Directory.EnumerateFileSystemEntries(change.Path, "*", SearchOption.AllDirectories).Any(e => !Directory.Exists(e)))
        {
            throw new NodeCommandException("conflict",
                $"{change.Path} still contains files; undo the changes inside it first.");
        }
        Directory.Delete(change.Path, recursive: true); // only empty sub-folders remain
        return null;
    }

    // ---------- Helpers ----------

    private FileChange NewChange(string command, FileChangeKind kind, string path) => new()
    {
        Id = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + "-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(3)).ToLowerInvariant(),
        Time = DateTimeOffset.Now,
        Command = command,
        Kind = kind,
        Path = System.IO.Path.GetFullPath(path),
    };

    private void CaptureBackup(FileChange change, string path)
    {
        var info = new FileInfo(path);
        change.Bytes = info.Length;
        change.LastWriteUtc = info.LastWriteTimeUtc;
        if (info.Length > _maxFileBytes)
        {
            change.Undoable = false;
            change.Note = $"文件大于 {_maxFileBytes / (1024 * 1024)} MB，未备份";
            return;
        }
        Directory.CreateDirectory(_blobsDir);
        change.Backup = change.Id;
        File.Copy(path, BlobPath(change.Backup), overwrite: true);
    }

    private void Save(FileChange change) =>
        File.WriteAllText(System.IO.Path.Combine(_changesDir, change.Id + ".json"), JsonSerializer.Serialize(change, JsonOptions));

    private static FileChange? Load(string file)
    {
        try
        {
            return JsonSerializer.Deserialize<FileChange>(File.ReadAllText(file), JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    // Keeps at most MaxChanges records and the stored bytes under the cap, dropping the oldest first.
    private void Prune()
    {
        if (!Directory.Exists(_changesDir)) return;
        var files = Directory.EnumerateFiles(_changesDir, "*.json")
            .OrderBy(f => System.IO.Path.GetFileName(f), StringComparer.Ordinal)
            .ToList();
        long total = Directory.Exists(_blobsDir) ? DirectorySize(_blobsDir) : 0;
        int i = 0;
        while (i < files.Count && (files.Count - i > MaxChanges || total > _maxTotalBytes))
        {
            var change = Load(files[i]);
            if (change?.Backup is { } backup)
            {
                string blob = BlobPath(backup);
                total -= File.Exists(blob) ? new FileInfo(blob).Length : Directory.Exists(blob) ? DirectorySize(blob) : 0;
                try { DeleteBlob(backup); } catch { }
            }
            try { File.Delete(files[i]); } catch { }
            i++;
        }
    }

    private string BlobPath(string backup) => System.IO.Path.Combine(_blobsDir, SafeId(backup));

    private void DeleteBlob(string backup)
    {
        string blob = BlobPath(backup);
        if (File.Exists(blob)) File.Delete(blob);
        else if (Directory.Exists(blob)) Directory.Delete(blob, recursive: true);
    }

    private static string SafeId(string id) =>
        new string(id.Where(c => char.IsAsciiLetterOrDigit(c) || c == '-').ToArray());

    // Directory.Move only works within one volume; across volumes copy the tree, then delete the source.
    private static void MoveDirectory(string from, string to)
    {
        if (string.Equals(System.IO.Path.GetPathRoot(from), System.IO.Path.GetPathRoot(to), StringComparison.OrdinalIgnoreCase))
        {
            Directory.Move(from, to);
            return;
        }
        Microsoft.VisualBasic.FileIO.FileSystem.CopyDirectory(from, to, overwrite: false);
        Directory.Delete(from, recursive: true);
    }

    private static long DirectorySize(string dir) =>
        Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);

    public static object Describe(FileChange c) => new
    {
        id = c.Id,
        time = c.Time.ToString("o"),
        command = c.Command,
        kind = c.Kind.ToString(),
        path = c.Path,
        from = c.FromPath,
        directory = c.IsDirectory,
        bytes = c.Bytes,
        can_undo = c.CanUndo,
        undone = c.UndoneAt is not null,
        note = c.Note,
    };
}
