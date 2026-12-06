using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace MuseDesktop;

/// <summary>Track 7 checks: checkpoints, files.history and files.undo (including undoing an undo).</summary>
internal static partial class SelfTest
{
    private static async Task VerifyCheckpointsAsync(string tempDir, string workspaceDir)
    {
        string dataDir = Path.Combine(tempDir, "checkpoint-node");
        Directory.CreateDirectory(dataDir);
        string lab = Path.Combine(workspaceDir, "undo-lab");
        Directory.CreateDirectory(lab);
        var settings = new AppSettings
        {
            FilesPermission = PermissionLevel.ReadAndInteract,
            RequireHumanApproval = true,
            WorkspaceScopeEnabled = true,
            WorkspaceRootPath = workspaceDir,
        };
        await using var host = new WindowsNodeHost(dataDir, settings, new PermissionGate(), _ => ApprovalDecision.Deny,
            new WindowsNodeHostOptions { CheckpointMaxFileBytes = 64 * 1024 });

        string report = Path.Combine(lab, "report.txt");
        File.WriteAllText(report, "v1 original");
        var originalStamp = new DateTime(2021, 5, 6, 7, 8, 9, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(report, originalStamp);
        string notes = Path.Combine(lab, "notes.md");
        string nested = Path.Combine(lab, "a", "b");
        string copy = Path.Combine(lab, "report-copy.txt");
        string moved = Path.Combine(lab, "a", "notes.md");

        var steps = new (string Command, object Args)[]
        {
            ("files.write", new { path = report, content = "v2 by muse" }),
            ("files.edit", new { path = report, old_text = "v2", new_text = "v3" }),
            ("files.write", new { path = notes, content = "# new" }),
            ("files.mkdir", new { path = nested, create_intermediates = true }),
            ("files.copy", new { path = report, destination = copy }),
            ("files.rename", new { path = notes, destination = moved }),
        };
        var changeIds = new string[steps.Length];
        for (int i = 0; i < steps.Length; i++)
        {
            var (ok, payload, code, message) = await host.ExecuteCommandAsync(steps[i].Command, Ser(steps[i].Args));
            changeIds[i] = ok ? ReadString(payload, "change_id") : "";
            if (!ok || changeIds[i].Length == 0)
            {
                Assert(false, $"{steps[i].Command} returned a change_id ({code} {message})");
            }
        }
        var kinds = host.Checkpoints.Recent(6).Select(c => c.Kind).ToArray();
        Assert(kinds.SequenceEqual(new[]
               {
                   FileChangeKind.Renamed, FileChangeKind.Created, FileChangeKind.FolderCreated,
                   FileChangeKind.Created, FileChangeKind.Modified, FileChangeKind.Modified,
               }) && host.Checkpoints.Find(changeIds[3])!.Path == Path.Combine(lab, "a"),
            "write / edit / new file / mkdir / copy / rename were each recorded with the right kind (mkdir records its top folder)");

        var (historyOk, historyPayload, _, _) = await host.ExecuteCommandAsync("files.history", Ser(new { limit = 10 }));
        Assert(historyOk && Ser(historyPayload).Contains(changeIds[5]), "files.history lists the recorded changes with their ids");

        var (undoLastOk, undoLastPayload, _, _) = await host.ExecuteCommandAsync("files.undo", Ser(new { last = 4 }));
        Assert(undoLastOk && ReadInt(undoLastPayload, "undone") == 4 && !File.Exists(copy) && !File.Exists(notes) &&
               !File.Exists(moved) && !Directory.Exists(Path.Combine(lab, "a")),
            "files.undo last=4 reverted the rename, copy, mkdir and new file, newest first");

        var (undoTwoOk, undoTwoPayload, _, _) = await host.ExecuteCommandAsync("files.undo", Ser(new { last = 2 }));
        Assert(undoTwoOk && File.ReadAllText(report) == "v1 original" && File.GetLastWriteTimeUtc(report) == originalStamp,
            "files.undo restored the original bytes and modified time of an overwritten and edited file");

        string reverseOfWrite = ReverseId(undoTwoPayload, changeIds[0]);
        string reverseOfNotes = ReverseId(undoLastPayload, changeIds[2]);
        var (redoOk, _, _, _) = await host.ExecuteCommandAsync("files.undo", Ser(new { ids = new[] { reverseOfWrite, reverseOfNotes } }));
        Assert(redoOk && File.ReadAllText(report) == "v2 by muse" && File.Exists(notes) && File.ReadAllText(notes) == "# new",
            "Undoing an undo (its reverse_id) brings the overwritten content and the moved-aside file back");

        string big = Path.Combine(lab, "big.bin");
        File.WriteAllBytes(big, new byte[100_000]);
        var (bigWriteOk, bigWritePayload, _, _) = await host.ExecuteCommandAsync("files.write", Ser(new { path = big, content = "small now" }));
        var (_, bigUndoPayload, _, _) = await host.ExecuteCommandAsync("files.undo",
            Ser(new { ids = new[] { ReadString(bigWritePayload, "change_id") } }));
        Assert(bigWriteOk && Ser(bigUndoPayload).Contains("not_undoable") && File.ReadAllText(big) == "small now",
            "A file over the backup limit is recorded as not undoable and left alone");

        settings.WorkspaceRootPath = Path.Combine(workspaceDir, "somewhere-else");
        Directory.CreateDirectory(settings.WorkspaceRootPath);
        var (_, outsidePayload, _, _) = await host.ExecuteCommandAsync("files.undo", Ser(new { ids = new[] { changeIds[1] } }));
        settings.WorkspaceRootPath = workspaceDir;
        Assert(Ser(outsidePayload).Contains("permission_denied"), "Muse can only undo changes inside the current Workspace Scope");

        int before = host.Checkpoints.Recent(500).Count;
        var (vmOk, _, vmCode, _) = await host.ExecuteCommandAsync("files.write",
            Ser(new { path = report, vm_path = "workspace/out/report.txt" }));
        Assert(!vmOk && vmCode == "vm_unavailable" && host.Checkpoints.Recent(500).Count == before &&
               File.ReadAllText(report) == "v2 by muse",
            "A failed write records nothing and leaves the file untouched");

        await using var restarted = new WindowsNodeHost(dataDir, settings, new PermissionGate());
        Assert(restarted.Checkpoints.Recent(500).Count == before && restarted.Checkpoints.Find(changeIds[0])?.UndoneAt is not null,
            "Checkpoint history and undo state survive a restart");
    }

    private static int ReadInt(object? payload, string property)
    {
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(payload));
        return doc.RootElement.TryGetProperty(property, out var v) && v.TryGetInt32(out int n) ? n : -1;
    }

    // Finds reverse_id for one change in a files.undo result.
    private static string ReverseId(object? undoPayload, string changeId)
    {
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(undoPayload));
        foreach (var result in doc.RootElement.GetProperty("results").EnumerateArray())
        {
            if (result.GetProperty("id").GetString() == changeId &&
                result.TryGetProperty("reverse_id", out var reverse) && reverse.ValueKind == JsonValueKind.String)
            {
                return reverse.GetString()!;
            }
        }
        return "";
    }
}
