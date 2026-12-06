using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace MuseDesktop;

/// <summary>
/// Track 4 checks: VM file transfer end-to-end through <see cref="HatchGatewayClient"/> against a
/// loopback Noise gateway, plus the rebindable-hotkey model.
/// </summary>
internal static partial class SelfTest
{
    private static async Task VerifyVmFileTransferAsync(string tempDir, string workspaceDir)
    {
        // --- Pure helpers ---
        Assert(VmFileTransfer.NormalizeVmPath("sandbox://workspace/./out//a.txt") == "workspace/out/a.txt" &&
               VmFileTransfer.BuildRawRoute("workspace/my file#1.txt") == "/fs/raw/workspace/my%20file%231.txt",
            "VmFileTransfer normalizes vm_path and percent-encodes /fs/raw segments");

        string[] badPaths = { "../etc/passwd", "/etc/passwd", "~/x", "C:/x", "workspace/", "a/../b", "bad\u0001name", "https://x/y" };
        var accepted = badPaths.Where(p => !RejectsVmPath(p)).ToList();
        Assert(accepted.Count == 0,
            $"VmFileTransfer rejects absolute, '..', home, drive, URL and control-char vm_path values (accepted: {string.Join(", ", accepted)})");

        Assert(VmFileTransfer.TryParseUploadedPath(Utf8("{\"path\":\"/home/muse/uploads/ab12/report.pdf\"}")) == "uploads/ab12/report.pdf" &&
               VmFileTransfer.TryParseUploadedPath(Utf8("{\"files\":[{\"path\":\"uploads/cd34/a.bin\"}]}")) == "uploads/cd34/a.bin" &&
               VmFileTransfer.TryParseUploadedPath(Utf8("{\"ok\":true}")) is null,
            "VmFileTransfer reads uploaded_path from absolute, nested and path-less /fs/upload responses");

        // --- Loopback gateway: real Noise XX responder + in-memory VM file routes ---
        await using var vm = new FakeNoiseGateway();
        vm.Start();
        byte[] vmRender = RandomBytes(200_000, seed: 7);
        vm.Files["workspace/out/render.bin"] = vmRender;
        vm.Directories["workspace/out"] = true;

        await using var gw = new HatchGatewayClient($"ws://127.0.0.1:{vm.Port}/v1/noise");
        await gw.ConnectAsync(new HatchVmLease("selftest-vm", "selftest-vm-token", IsDefault: true, IsConfidential: false));
        Assert(gw.IsConnected, "HatchGatewayClient completed a Noise XX handshake with the loopback gateway");

        var echoTasks = Enumerable.Range(0, 16)
            .Select(i => gw.RequestAsync("POST", "/echo", Utf8("ping-" + i), "text/plain"))
            .ToList();
        byte[] streamed = RandomBytes(400_000, seed: 11);
        var streamedTask = gw.RequestAsync("POST", "/echo", streamed, "application/octet-stream");
        var echoes = await Task.WhenAll(echoTasks);
        var streamedEcho = await streamedTask;
        bool echoesOk = echoes.Select((r, i) => r.Status == 200 && r.Text == "ping-" + i).All(ok => ok);
        Assert(echoesOk && streamedEcho.Body.AsSpan().SequenceEqual(streamed),
            $"Gateway interleaved 16 requests with a 400 KB BodyChunk-streamed body in nonce order {vm.ErrorSuffix}");

        bool tooLarge = false;
        try { await gw.RequestAsync("GET", "/big?n=300000", maxResponseBytes: 100_000); }
        catch (HatchResponseTooLargeException) { tooLarge = true; }
        Assert(tooLarge, "Gateway stops buffering a response past maxResponseBytes");

        bool timedOut = false;
        try { await gw.RequestAsync("POST", "/hang", idleTimeout: TimeSpan.FromMilliseconds(400)); }
        catch (TimeoutException) { timedOut = true; }
        bool resetSeen = await WaitUntilAsync(
            () => vm.HungStreams.Any(id => vm.ResetStreams.Contains(id)), TimeSpan.FromSeconds(3));
        Assert(timedOut && resetSeen && gw.IsConnected,
            "Gateway idle timeout fired, sent a stream Reset, and kept the connection open");

        // --- WindowsNodeHost commands end-to-end through the gateway ---
        var settings = new AppSettings
        {
            FilesPermission = PermissionLevel.ReadAndInteract,
            RequireHumanApproval = true,
            WorkspaceScopeEnabled = true,
            WorkspaceRootPath = workspaceDir,
        };
        await using var host = new WindowsNodeHost(tempDir, settings, new PermissionGate(), _ => ApprovalDecision.Deny,
            new WindowsNodeHostOptions
            {
                VmRequestSender = (method, route, body, contentType, maxBytes, idle, ct) =>
                    gw.RequestAsync(method, route, body, contentType, HatchServiceType.Daemon, idle, maxBytes, ct),
            });

        var catalog = WindowsNodeHost.BuildCommandsCatalog();
        Assert(catalog.ContainsKey("files.upload") && JsonSerializer.Serialize(catalog["files.write"]).Contains("vm_path"),
            "commands_v2 catalog advertises files.upload and files.write vm_path");

        string transferDir = Path.Combine(workspaceDir, "transfer");
        Directory.CreateDirectory(transferDir);
        string localBin = Path.Combine(transferDir, "scene.bin");
        byte[] localBytes = RandomBytes(300_000, seed: 3);
        File.WriteAllBytes(localBin, localBytes);

        var (upOk, upPayload, upCode, upMsg) = await host.ExecuteCommandAsync("files.upload", Ser(new { path = localBin }));
        string uploadedPath = upOk ? ReadString(upPayload, "uploaded_path") : "";
        bool storedOk = vm.Files.TryGetValue(uploadedPath, out var stored) && stored.AsSpan().SequenceEqual(localBytes);
        Assert(upOk && uploadedPath.StartsWith("uploads/", StringComparison.Ordinal) && storedOk,
            $"files.upload copied a 300 KB binary to the VM as '{uploadedPath}' {upCode} {upMsg}".TrimEnd());

        string roundTrip = Path.Combine(transferDir, "scene-copy.bin");
        var (rtOk, _, rtCode, rtMsg) = await host.ExecuteCommandAsync("files.write",
            Ser(new { path = roundTrip, vm_path = uploadedPath }));
        Assert(rtOk && File.Exists(roundTrip) && File.ReadAllBytes(roundTrip).AsSpan().SequenceEqual(localBytes),
            $"files.write vm_path round-tripped the uploaded bytes {rtCode} {rtMsg}".TrimEnd());

        string renderCopy = Path.Combine(transferDir, "render.bin");
        var (dlOk, _, dlCode, dlMsg) = await host.ExecuteCommandAsync("files.write",
            Ser(new { path = renderCopy, vm_path = "sandbox://workspace/out/render.bin" }));
        Assert(dlOk && File.ReadAllBytes(renderCopy).AsSpan().SequenceEqual(vmRender),
            $"files.write vm_path copied a 200 KB VM file (Response + BodyChunk frames) byte-for-byte {dlCode} {dlMsg}".TrimEnd());

        string dirTarget = Path.Combine(transferDir, "folder.bin");
        var (dirOk, _, dirCode, _) = await host.ExecuteCommandAsync("files.write",
            Ser(new { path = dirTarget, vm_path = "workspace/out" }));
        Assert(!dirOk && dirCode == "vm_path_not_file" && !File.Exists(dirTarget),
            "files.write refused a VM folder (vm_path_not_file) and wrote nothing");

        string hugeTarget = Path.Combine(transferDir, "huge.bin");
        var (hugeOk, _, hugeCode, _) = await host.ExecuteCommandAsync("files.write",
            Ser(new { path = hugeTarget, vm_path = "workspace/huge.bin" }));
        Assert(!hugeOk && hugeCode == "file_too_large" && !File.Exists(hugeTarget) && !vm.RawRequests.Contains("workspace/huge.bin"),
            "files.write refused a 60 MB VM file from /fs/stat before downloading it");

        var (escOk, _, escCode, _) = await host.ExecuteCommandAsync("files.write",
            Ser(new { path = Path.Combine(transferDir, "passwd"), vm_path = "../etc/passwd" }));
        var (bothOk, _, bothCode, _) = await host.ExecuteCommandAsync("files.write",
            Ser(new { path = Path.Combine(transferDir, "both.txt"), content = "x", vm_path = uploadedPath }));
        Assert(!escOk && escCode == "invalid_vm_path" && !bothOk && bothCode == "invalid_params",
            "files.write rejected a vm_path outside the VM home and content + vm_path together");

        var (folderOk, _, folderCode, _) = await host.ExecuteCommandAsync("files.upload", Ser(new { path = transferDir }));
        var (outsideOk, _, outsideCode, _) = await host.ExecuteCommandAsync("files.upload", Ser(new { path = @"C:\Windows\win.ini" }));
        Assert(!folderOk && folderCode == "not_regular_file" && !outsideOk && outsideCode == "permission_denied",
            "files.upload refused a folder and a file outside the Workspace Scope");

        var (binReadOk, _, binReadCode, binReadMsg) = await host.ExecuteCommandAsync("files.read", Ser(new { path = localBin }));
        Assert(!binReadOk && binReadCode == "unsupported_content" && (binReadMsg ?? "").Contains("files.upload"),
            "files.read points binary files to files.upload instead of returning garbage text");

        Assert(vm.Error is null, "Loopback gateway saw no protocol errors" + vm.ErrorSuffix);
    }

    private static void VerifyHotkeys(string tempDir)
    {
        static string Fmt(string text) => HotkeyParser.TryParse(text, out var chord) ? chord.ToString() : "<invalid>";
        static HotkeyChord P(string text)
        {
            HotkeyParser.TryParse(text, out var chord);
            return chord;
        }

        Assert(Fmt("ctrl+shift+space") == "Ctrl+Shift+Space" && Fmt("Ctrl++") == "Ctrl+Plus" &&
               Fmt("alt+LEFT") == "Alt+Left" && Fmt("win+alt+k") == "Alt+Win+K" && Fmt("F5") == "F5" &&
               Fmt("Ctrl+Num0") == "Ctrl+Num0" && Fmt("") == "" && Fmt("Ctrl+Shift") == "<invalid>" &&
               Fmt("Ctrl+A+B") == "<invalid>",
            "HotkeyParser parses and formats chords (Ctrl++ alias, Win, keypad, disabled, invalid)");

        var quick = P("Ctrl+Shift+Space");
        Assert(quick.NativeModifiers == 0x0006 && quick.VirtualKey == 0x20 && HotkeyChord.FromNative(0x0006, 0x20) == quick,
            "HotkeyChord maps Ctrl+Shift+Space to RegisterHotKey MOD_CONTROL|MOD_SHIFT + VK_SPACE and back");

        var globalAction = HotkeyCatalog.Find(HotkeyCatalog.QuickChat)!;
        var inAppAction = HotkeyCatalog.Find(HotkeyCatalog.ToggleSite)!;
        Assert(HotkeyParser.Validate(globalAction, P("Shift+A")) is not null &&
               HotkeyParser.Validate(globalAction, P("Win+Alt+K")) is null &&
               HotkeyParser.Validate(inAppAction, P("Win+K")) is not null &&
               HotkeyParser.Validate(inAppAction, P("K")) is not null &&
               HotkeyParser.Validate(inAppAction, P("Ctrl+C")) is not null &&
               HotkeyParser.Validate(inAppAction, P("F6")) is null,
            "HotkeyParser rejects unsafe global / in-app chords and reserved editing keys");

        var defaults = HotkeyCatalog.Defaults();
        var clash = new Dictionary<string, string>(defaults) { [HotkeyCatalog.GoHome] = "Ctrl+Num0" };
        Assert(HotkeyParser.ValidateBindings(defaults) is null && HotkeyParser.ValidateBindings(clash) is not null,
            "Default hotkeys validate; Ctrl+Num0 vs Ctrl+0 is reported as a conflict");

        string legacyDir = Path.Combine(tempDir, "legacy-hotkeys");
        Directory.CreateDirectory(legacyDir);
        File.WriteAllText(AppSettings.GetSettingsPath(legacyDir), "{\"QuickChatModifiers\":1,\"QuickChatVirtualKey\":81}");
        var migrated = AppSettings.Load(legacyDir);
        migrated.Hotkeys![HotkeyCatalog.SaveClip] = "";
        migrated.Save(legacyDir);
        var reloaded = AppSettings.Load(legacyDir);
        Assert(reloaded.GetHotkey(HotkeyCatalog.QuickChat) == "Alt+Q" &&
               reloaded.GetHotkey(HotkeyCatalog.SaveClip) == "" &&
               reloaded.GetHotkey(HotkeyCatalog.ZoomIn) == "Ctrl+Plus" &&
               reloaded.QuickChatModifiers == 0x0001 && reloaded.QuickChatVirtualKey == 0x51,
            "AppSettings migrates the v3.0 Quick Chat hotkey and persists a disabled shortcut");
    }

    private static bool RejectsVmPath(string vmPath)
    {
        try
        {
            VmFileTransfer.NormalizeVmPath(vmPath);
            return false;
        }
        catch (NodeCommandException ex)
        {
            return ex.Code == "invalid_vm_path";
        }
    }

    private static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s);

    private static string Ser(object? o) => JsonSerializer.Serialize(o);

    private static string ReadString(object? payload, string property)
    {
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(payload));
        return doc.RootElement.TryGetProperty(property, out var v) ? v.GetString() ?? "" : "";
    }

    // Deterministic pseudo-random bytes; byte 0 is NUL so the data is unmistakably binary.
    private static byte[] RandomBytes(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        bytes[0] = 0;
        return bytes;
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            await Task.Delay(50);
        }
        return condition();
    }
}
