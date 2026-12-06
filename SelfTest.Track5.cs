using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;

namespace MuseDesktop;

/// <summary>
/// Track 5 checks: the device node's live invoke loop and reconnects against the loopback gateway,
/// the node audit log, and the new local commands (tags, notify, privilege, serve).
/// </summary>
internal static partial class SelfTest
{
    private const string TestAbra = "ABRA_Test_Token_1234567890_ABCDEF";

    private static async Task VerifyNodeResilienceAsync(string tempDir, string workspaceDir)
    {
        await using var vm = new FakeNoiseGateway { RejectIds = new[] { "files.get_tags" } };
        vm.Start();

        string nodeDir = Path.Combine(tempDir, "node-e2e");
        Directory.CreateDirectory(nodeDir);
        var settings = new AppSettings
        {
            FilesPermission = PermissionLevel.ReadAndInteract,
            ExecPermission = PermissionLevel.ReadAndInteract,
            DesktopCuaPermission = PermissionLevel.ReadAndInteract,
            RequireHumanApproval = true,
            WorkspaceScopeEnabled = true,
            WorkspaceRootPath = workspaceDir,
        };
        var notifications = new ConcurrentQueue<(string Title, string Body)>();
        await using var host = new WindowsNodeHost(nodeDir, settings, new PermissionGate(), _ => ApprovalDecision.Deny,
            new WindowsNodeHostOptions
            {
                LeaseProvider = (_, _) => Task.FromResult(new List<HatchVmLease> { new("selftest-vm", "selftest-vm-token", true, false) }),
                GatewayFactory = () => new HatchGatewayClient($"ws://127.0.0.1:{vm.Port}/v1/noise"),
                TokenProvider = () => TestAbra,
                HeartbeatInterval = TimeSpan.FromMilliseconds(150),
                ReconnectDelays = new[] { TimeSpan.FromMilliseconds(100) },
                Notify = (title, body) => notifications.Enqueue((title, body)),
                OpenUrl = _ => { },
            });

        await host.StartAsync(TestAbra);
        bool subscribed = await WaitUntilAsync(() => vm.HasLiveSubscription, TimeSpan.FromSeconds(3));
        Assert(host.Status == "Online" && vm.Registrations == 1 && subscribed && host.RejectedCommandIds.Contains("files.get_tags"),
            $"WindowsNodeHost registered, subscribed to /chat/subscribe and read rejected_ids (status {host.Status}) {vm.ErrorSuffix}".TrimEnd());

        await vm.PushEventAsync(InvokeEvent("node.invoke", "inv-ping-1", "ping", "{}"));
        bool pinged = await WaitUntilAsync(() => vm.InvokeResults.ContainsKey("inv-ping-1"), TimeSpan.FromSeconds(3));
        Assert(pinged && vm.InvokeAcks.Contains("inv-ping-1") && vm.InvokeResults["inv-ping-1"].Contains("pong") &&
               vm.InvokeResultPaths["inv-ping-1"] == "/nodes/invoke-result",
            "node.invoke ping was acked and answered over /nodes/invoke-result");

        string notePath = Path.Combine(workspaceDir, "node-e2e-note.txt");
        File.WriteAllText(notePath, "hello from the node e2e test");
        await vm.PushEventAsync(InvokeEvent("client.invoke", "inv-read-1", "files.read", Ser(new { path = notePath })));
        bool read = await WaitUntilAsync(() => vm.InvokeResults.ContainsKey("inv-read-1"), TimeSpan.FromSeconds(3));
        Assert(read && vm.InvokeResultPaths["inv-read-1"] == "/client/invoke-result" &&
               vm.InvokeResults["inv-read-1"].Contains("hello from the node e2e test"),
            "client.invoke files.read was answered over /client/invoke-result");

        await vm.PushEventAsync(InvokeEvent("node.invoke", "inv-ping-1", "ping", "{}"));
        await Task.Delay(400);
        Assert(vm.ResultCounts["inv-ping-1"] == 1, "A redelivered invoke_id was executed only once");

        Assert(await WaitUntilAsync(() => vm.Heartbeats >= 2, TimeSpan.FromSeconds(3)), "WindowsNodeHost sends node heartbeats");

        await vm.EndSubscriptionAsync();
        bool resubscribed = await WaitUntilAsync(
            () => vm.Registrations >= 2 && vm.HasLiveSubscription && host.Status == "Online", TimeSpan.FromSeconds(5));
        Assert(resubscribed && host.ReconnectCount >= 1,
            $"Node re-registered and re-subscribed after the gateway ended the event stream (reconnects {host.ReconnectCount})");

        vm.DropConnection();
        bool reconnected = await WaitUntilAsync(
            () => vm.Registrations >= 3 && vm.HasLiveSubscription && host.Status == "Online", TimeSpan.FromSeconds(5));
        if (reconnected) await vm.PushEventAsync(InvokeEvent("node.invoke", "inv-ping-2", "ping", "{}"));
        bool pinged2 = reconnected && await WaitUntilAsync(() => vm.InvokeResults.ContainsKey("inv-ping-2"), TimeSpan.FromSeconds(3));
        Assert(pinged2 && host.ReconnectCount >= 2,
            $"Node reconnected after a dropped connection and kept answering invokes (reconnects {host.ReconnectCount})");

        await vm.PushEventAsync(InvokeEvent("node.invoke", "inv-notify", "system.notify", Ser(new { title = "Build", body = "Site is ready" })));
        await vm.PushEventAsync(InvokeEvent("node.invoke", "inv-priv", "system.privilege", "{}"));
        string secretPath = Path.Combine(workspaceDir, "secret-note.txt");
        await vm.PushEventAsync(InvokeEvent("node.invoke", "inv-write", "files.write",
            Ser(new { path = secretPath, content = "TOP-SECRET-CONTENT" })));
        bool answered = await WaitUntilAsync(() => new[] { "inv-notify", "inv-priv", "inv-write" }.All(vm.InvokeResults.ContainsKey),
            TimeSpan.FromSeconds(3));
        Assert(answered && notifications.Any(n => n.Title == "Build" && n.Body == "Site is ready") &&
               vm.InvokeResults["inv-priv"].Contains("elevation_type") && File.ReadAllText(secretPath) == "TOP-SECRET-CONTENT",
            "system.notify reached the tray hook, system.privilege reported elevation, files.write ran via the gateway");

        var audit = host.AuditLog.Recent(50);
        string auditText = File.ReadAllText(host.AuditLog.FilePath);
        var writeEntry = audit.FirstOrDefault(e => e.InvokeId == "inv-write");
        string loggedContent = writeEntry?.Params is { } p && p.TryGetProperty("content", out var c) ? c.GetString() ?? "" : "";
        bool pingOnce = audit.Count(e => e.InvokeId == "inv-ping-1") == 1;
        bool readLogged = audit.Any(e => e.InvokeId == "inv-read-1" && e.Ok && e.Channel == "client");
        bool contentHidden = !auditText.Contains("TOP-SECRET-CONTENT") && loggedContent == "<18 chars>";
        Assert(pingOnce && readLogged && contentHidden,
            "node-log.jsonl recorded each invoke once, with channel and outcome, and only the length of file content " +
            $"(entries {audit.Count}, ping once {pingOnce}, read logged {readLogged}, content '{loggedContent}')");

        await host.StopAsync();
        int connectionsAtStop = vm.Connections;
        await Task.Delay(500);
        Assert(host.Status == "Disconnected" && vm.Connections == connectionsAtStop,
            "StopAsync took the node offline without further reconnects");
        Assert(vm.Error is null, "Loopback gateway saw no protocol errors across reconnects " + vm.ErrorSuffix);
    }

    private static async Task VerifyLocalNodeCommandsAsync(string tempDir, string workspaceDir)
    {
        var settings = new AppSettings
        {
            FilesPermission = PermissionLevel.ReadAndInteract,
            ExecPermission = PermissionLevel.ReadAndInteract,
            RequireHumanApproval = true,
            WorkspaceScopeEnabled = true,
            WorkspaceRootPath = workspaceDir,
        };
        var opened = new ConcurrentQueue<string>();
        await using var host = new WindowsNodeHost(tempDir, settings, new PermissionGate(), _ => ApprovalDecision.Deny,
            new WindowsNodeHostOptions { OpenUrl = url => opened.Enqueue(url) });

        // --- files.update_tags / files.get_tags / files.search tag= ---
        string tagged = Path.Combine(workspaceDir, "tagged.txt");
        File.WriteAllText(tagged, "x");
        var mtime = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(tagged, mtime);
        var (addOk, _, addCode, addMsg) = await host.ExecuteCommandAsync("files.update_tags",
            Ser(new { path = tagged, add = new[] { "Invoice", "2026" } }));
        var (removeOk, _, _, _) = await host.ExecuteCommandAsync("files.update_tags", Ser(new { path = tagged, remove = new[] { "2026" } }));
        var (getOk, getPayload, _, _) = await host.ExecuteCommandAsync("files.get_tags", Ser(new { path = tagged }));
        var (searchOk, searchPayload, _, _) = await host.ExecuteCommandAsync("files.search",
            Ser(new { path = workspaceDir, tag = "invoice", recursive = false }));
        string tags = Ser(getPayload);
        Assert(addOk && removeOk && getOk && tags.Contains("Invoice") && !tags.Contains("2026") &&
               File.GetLastWriteTimeUtc(tagged) == mtime && searchOk && Ser(searchPayload).Contains("tagged.txt"),
            $"files.update_tags / get_tags / search tag= work via the NTFS stream and keep the modified time {addCode} {addMsg}".TrimEnd());

        var (bothOk, _, bothCode, _) = await host.ExecuteCommandAsync("files.update_tags",
            Ser(new { path = tagged, add = new[] { "A" }, remove = new[] { "A" } }));
        string taggedDir = Path.Combine(workspaceDir, "tagged-folder");
        Directory.CreateDirectory(taggedDir);
        var (dirOk, dirPayload, dirCode, dirMsg) = await host.ExecuteCommandAsync("files.update_tags",
            Ser(new { path = taggedDir, add = new[] { "Project" } }));
        Assert(!bothOk && bothCode == "invalid_params" && dirOk && Ser(dirPayload).Contains("Project"),
            $"files.update_tags rejects a name in both lists and tags folders {dirCode} {dirMsg}".TrimEnd());

        // --- system.serve / serve_open / serve_stop ---
        string site = Path.Combine(workspaceDir, "site");
        Directory.CreateDirectory(Path.Combine(site, "css"));
        File.WriteAllText(Path.Combine(site, "index.html"), "<h1>Muse preview</h1>");
        File.WriteAllText(Path.Combine(site, "css", "app.css"), "body{}");
        File.WriteAllText(Path.Combine(site, ".env"), "SECRET=1");

        var (serveOk, servePayload, serveCode, serveMsg) = await host.ExecuteCommandAsync("system.serve", Ser(new { path = site }));
        Assert(serveOk, $"system.serve started a preview server {serveCode} {serveMsg}".TrimEnd());
        string url = ReadString(servePayload, "url");
        string serveId = ReadString(servePayload, "serve_id");
        int port = new Uri(url).Port;

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        string index = await http.GetStringAsync(url);
        using var css = await http.GetAsync(url + "css/app.css");
        using var dotFile = await http.GetAsync(url + ".env");
        using var traversal = await http.GetAsync(url + "..%2F..%2Fwin.ini");
        using var rebind = new HttpRequestMessage(HttpMethod.Get, url);
        rebind.Headers.Host = "attacker.example:" + port;
        using var rebindResponse = await http.SendAsync(rebind);
        Assert(index.Contains("Muse preview") && css.StatusCode == HttpStatusCode.OK &&
               css.Content.Headers.ContentType?.MediaType == "text/css" &&
               dotFile.StatusCode == HttpStatusCode.NotFound &&
               traversal.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden &&
               rebindResponse.StatusCode == HttpStatusCode.Forbidden,
            "system.serve serves index.html and assets, hides dot-files, blocks traversal and foreign Host headers");

        var (againOk, againPayload, _, _) = await host.ExecuteCommandAsync("system.serve", Ser(new { path = site }));
        var (openOk, _, _, _) = await host.ExecuteCommandAsync("system.serve_open", Ser(new { serve_id = serveId, path = "css/app.css" }));
        var (stopOk, _, _, _) = await host.ExecuteCommandAsync("system.serve_stop", Ser(new { serve_id = serveId }));
        bool refusedAfterStop = false;
        try { await http.GetStringAsync(url); }
        catch (HttpRequestException) { refusedAfterStop = true; }
        catch (TaskCanceledException) { refusedAfterStop = true; }
        Assert(againOk && ReadString(againPayload, "serve_id") == serveId && openOk &&
               opened.Contains(url + "css/app.css") && stopOk && refusedAfterStop,
            "system.serve reuses the running server; serve_open and serve_stop work");

        settings.SystemServeEnabled = false;
        var (offOk, _, offCode, _) = await host.ExecuteCommandAsync("system.serve", Ser(new { path = site }));
        settings.SystemServeEnabled = true;
        settings.WorkspaceScopeEnabled = false;
        var (broadOk, _, broadCode, _) = await host.ExecuteCommandAsync("system.serve", Ser(new { path = "~" }));
        settings.WorkspaceScopeEnabled = true;
        var (outsideOk, _, outsideCode, _) = await host.ExecuteCommandAsync("system.serve", Ser(new { path = @"C:\Windows" }));
        Assert(!offOk && offCode == "serve_disabled" && !broadOk && broadCode == "serve_root_too_broad" &&
               !outsideOk && outsideCode == "permission_denied",
            "system.serve refuses when turned off, for the profile root, and outside the Workspace Scope");

        var (noHookOk, _, noHookCode, _) = await host.ExecuteCommandAsync("system.notify", Ser(new { body = "hi" }));
        var (unknownOk, _, unknownCode, _) = await host.ExecuteCommandAsync("system.does_not_exist", "{}");
        Assert(!noHookOk && noHookCode == "unavailable" && !unknownOk && unknownCode is "permission_denied" or "unsupported_command",
            "system.notify without a tray hook and unknown commands fail with clear codes");
    }

    private static object InvokeEvent(string eventName, string invokeId, string commandId, string paramsJson) => new
    {
        type = "event",
        @event = eventName,
        payload = new { invoke_id = invokeId, command_id = commandId, params_json = paramsJson },
    };
}
