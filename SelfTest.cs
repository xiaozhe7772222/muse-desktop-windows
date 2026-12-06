using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace MuseDesktop;

/// <summary>
/// Headless automated verification suite executed via `Muse.exe --self-test`.
/// Tests x64 SendInput struct alignment, AppSettings roundtrip, WinCUA coordinate
/// mapping &amp; screenshot capture, BridgeServer endpoints, 3-Tier PermissionGate,
/// Workspace sandboxing, and Human-in-the-Loop approval gating.
/// </summary>
internal static partial class SelfTest
{
    public static async Task<int> RunAsync()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "MuseDesktop_SelfTest_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        string workspaceDir = Path.Combine(tempDir, "workspace");
        Directory.CreateDirectory(workspaceDir);

        ApprovalDecision nextApprovalDecision = ApprovalDecision.Deny;
        BridgeServer? server = null;

        try
        {
            // 1. x64 SendInput struct layout size check
            int inputSize = Marshal.SizeOf<WinCuaEngine.INPUT>();
            Assert(inputSize == 40, $"Marshal.SizeOf<WinCuaEngine.INPUT>() == 40 on x64 (actual: {inputSize})");

            // 2. AppSettings save/load roundtrip
            var settings = new AppSettings
            {
                BridgePort = 18765,
                ActiveProfile = "Work",
                FilesPermission = PermissionLevel.ReadAndInteract,
                ExecPermission = PermissionLevel.ReadAndInteract,
                DesktopCuaPermission = PermissionLevel.ReadAndInteract,
                ConnectorsPermission = PermissionLevel.ReadAndInteract,
                RequireHumanApproval = true,
                WorkspaceScopeEnabled = false,
                WorkspaceRootPath = workspaceDir,
                MuseLoginEmail = "tester@example.com",
                OtpHelperBaseUrl = "https://otp.example.invalid",
            };
            settings.Save(tempDir);
            var loaded = AppSettings.Load(tempDir);
            Assert(loaded.BridgePort == 18765 && loaded.ActiveProfile == "Work" &&
                   loaded.MuseLoginEmail == "tester@example.com" &&
                   loaded.OtpHelperBaseUrl == "https://otp.example.invalid",
                "AppSettings save/load roundtrip (incl. AutoLogin settings)");

            // 3. WinCUA coordinate normalization + screenshot
            var primary = Screen.PrimaryScreen!.Bounds;
            var p0 = WinCuaEngine.NormalizeToPixel(0, 0);
            var pMid = WinCuaEngine.NormalizeToPixel(500, 500);
            var pMax = WinCuaEngine.NormalizeToPixel(1000, 1000);
            Assert(p0.PixelX == primary.Left && p0.PixelY == primary.Top && p0.AbsX == 0 && p0.AbsY == 0,
                $"WinCUA normalize [0,0] -> ({p0.PixelX},{p0.PixelY})");
            Assert(Math.Abs(pMid.PixelX - (primary.Left + primary.Width / 2)) <= 1 &&
                   Math.Abs(pMid.PixelY - (primary.Top + primary.Height / 2)) <= 1,
                $"WinCUA normalize [500,500] -> ({pMid.PixelX},{pMid.PixelY})");
            Assert(pMax.PixelX == primary.Left + primary.Width - 1 &&
                   pMax.PixelY == primary.Top + primary.Height - 1 &&
                   pMax.AbsX == 65535 && pMax.AbsY == 65535,
                $"WinCUA normalize [1000,1000] -> ({pMax.PixelX},{pMax.PixelY})");

            bool desktopCaptureAvailable = false;
            try
            {
                using var shotDoc = JsonDocument.Parse(JsonSerializer.Serialize(WinCuaEngine.CapturePrimaryScreenshot()));
                string b64 = shotDoc.RootElement.GetProperty("pngBase64").GetString() ?? "";
                Assert(b64.Length > 1000, $"WinCUA live screenshot captured ({b64.Length} base64 chars)");
                desktopCaptureAvailable = true;
            }
            catch (InvalidOperationException ex)
            {
                Console.WriteLine("[SKIP-HEADLESS] Live desktop screenshot skipped (no interactive desktop DC): " + ex.Message);
            }

            // 4. BridgeServer live HTTP checks
            var gate = new PermissionGate();
            server = new BridgeServer(tempDir, loaded, gate, _ => nextApprovalDecision);
            server.Start();
            Assert(server.Running, $"BridgeServer listening on :{loaded.BridgePort}");

            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{loaded.BridgePort}") };

            // /health (no auth)
            var healthResp = await http.GetAsync("/health");
            Assert(healthResp.StatusCode == HttpStatusCode.OK, "GET /health -> 200");
            using (var doc = JsonDocument.Parse(await healthResp.Content.ReadAsStringAsync()))
            {
                string ver = doc.RootElement.GetProperty("data").GetProperty("version").GetString() ?? "";
                Assert(ver == "3.0.0", $"GET /health version == 3.0.0 (actual: {ver})");
            }

            // Unauthorized call -> 401
            var unauthResp = await http.GetAsync("/info");
            Assert(unauthResp.StatusCode == HttpStatusCode.Unauthorized, "Unauthorized GET /info -> 401");

            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", server.Token);

            // Authorized /info, /permissions, /cua/screen-info
            Assert((await http.GetAsync("/info")).StatusCode == HttpStatusCode.OK, "Authorized GET /info -> 200");
            Assert((await http.GetAsync("/permissions")).StatusCode == HttpStatusCode.OK, "Authorized GET /permissions -> 200");
            Assert((await http.GetAsync("/cua/screen-info")).StatusCode == HttpStatusCode.OK, "Authorized GET /cua/screen-info -> 200");

            // /cua/action & /cua/batch
            var cuaActResp = await PostJsonAsync(http, "/cua/action", new
            {
                action = "wait",
                duration = 0.05,
                includeScreenshot = desktopCaptureAvailable,
            });
            Assert(cuaActResp.StatusCode == HttpStatusCode.OK,
                $"POST /cua/action (wait, includeScreenshot={desktopCaptureAvailable}) -> 200");
            if (desktopCaptureAvailable)
            {
                using var doc = JsonDocument.Parse(await cuaActResp.Content.ReadAsStringAsync());
                string b64 = doc.RootElement.GetProperty("data").GetProperty("screenshot").GetProperty("pngBase64").GetString() ?? "";
                Assert(b64.Length > 1000, "POST /cua/action returned fresh screenshot");
            }

            var cuaBatchResp = await PostJsonAsync(http, "/cua/batch", new
            {
                includeScreenshot = desktopCaptureAvailable,
                actions = new object[]
                {
                    new { action = "mouse_move", coordinate = new[] { 500, 500 } },
                    new { action = "wait", duration = 0.05 },
                },
            });
            Assert(cuaBatchResp.StatusCode == HttpStatusCode.OK,
                $"POST /cua/batch (includeScreenshot={desktopCaptureAvailable}) -> 200");

            // 5. PermissionGate enforcement (ReadOnly & Off)
            loaded.FilesPermission = PermissionLevel.ReadOnly;
            Assert((await PostJsonAsync(http, "/files/list", new { path = workspaceDir })).StatusCode == HttpStatusCode.OK,
                "Files ReadOnly allows /files/list -> 200");
            Assert((await PostJsonAsync(http, "/files/mkdir", new { path = Path.Combine(workspaceDir, "sub") })).StatusCode == HttpStatusCode.Forbidden,
                "Files ReadOnly blocks /files/mkdir -> 403");

            loaded.FilesPermission = PermissionLevel.Off;
            Assert((await PostJsonAsync(http, "/files/list", new { path = workspaceDir })).StatusCode == HttpStatusCode.Forbidden,
                "Files Off blocks /files/list -> 403");

            // 6. Workspace Scope enforcement
            loaded.FilesPermission = PermissionLevel.ReadAndInteract;
            loaded.WorkspaceScopeEnabled = true;
            loaded.WorkspaceRootPath = workspaceDir;
            string insideFile = Path.Combine(workspaceDir, "hello.txt");
            File.WriteAllText(insideFile, "muse-v3");

            Assert((await PostJsonAsync(http, "/files/read-text", new { path = insideFile })).StatusCode == HttpStatusCode.OK,
                "Workspace Scope allows reading inside workspace -> 200");
            Assert((await PostJsonAsync(http, "/files/read-text", new { path = @"C:\Windows\win.ini" })).StatusCode == HttpStatusCode.Forbidden,
                "Workspace Scope blocks reading C:\\Windows\\win.ini -> 403");

            // 7. Human-in-the-Loop mock callback
            loaded.RequireHumanApproval = true;
            nextApprovalDecision = ApprovalDecision.Deny;
            Assert((await PostJsonAsync(http, "/files/delete", new { path = insideFile, confirm = true })).StatusCode == HttpStatusCode.Forbidden,
                "Human Approval Deny blocks /files/delete -> 403");
            Assert(File.Exists(insideFile), "File preserved after Human Approval Deny");

            nextApprovalDecision = ApprovalDecision.AllowOnce;
            Assert((await PostJsonAsync(http, "/files/delete", new { path = insideFile, confirm = true })).StatusCode == HttpStatusCode.OK,
                "Human Approval AllowOnce permits /files/delete -> 200");
            Assert(!File.Exists(insideFile), "File deleted after Human Approval AllowOnce");

            // 8. SessionTokenVault (ABRA validation + DPAPI roundtrip)
            Assert(!SessionTokenVault.IsValidAbraToken("short"), "Rejects invalid ABRA token");
            string fakeAbra = "ABRA_Test_Token_1234567890_ABCDEF";
            Assert(SessionTokenVault.IsValidAbraToken(fakeAbra), "Accepts valid ABRA token format");

            var vault1 = new SessionTokenVault(tempDir);
            bool captured = vault1.TryCaptureAuthorizationHeader("Bearer " + fakeAbra, "Work");
            Assert(captured && vault1.HasAbraToken && vault1.AbraTokenFingerprint.Length == 8,
                "SessionTokenVault captured ABRA token with 8-char SHA256 fingerprint");

            var vault2 = new SessionTokenVault(tempDir);
            vault2.LoadForProfile("Work");
            Assert(vault2.GetAbraToken() == fakeAbra,
                "SessionTokenVault DPAPI encrypted persistence roundtrip");

            bool leaseCaptured = vault1.TryCaptureNoiseWebSocketUrl(
                "wss://hatch.metaaivm.com/v1/noise?vm_id=vm-test-123&auth_token=tok_secret_abcdef123456&app_id=web",
                "Work");
            Assert(leaseCaptured && vault1.HasDirectLease && vault1.GetDirectLease()?.VmName == "vm-test-123",
                "SessionTokenVault captured direct VM lease from Noise WebSocket URL");

            var vault3 = new SessionTokenVault(tempDir);
            vault3.LoadForProfile("Work");
            Assert(vault3.GetDirectLease()?.VmName == "vm-test-123" &&
                   vault3.GetDirectLease()?.VmAuthToken == "tok_secret_abcdef123456",
                "SessionTokenVault DPAPI encrypted VM lease persistence roundtrip");

            // 9. AutoLoginController OTP polling (skips stale mboxId=8, accepts fresh mboxId=9)
            await VerifyOtpPollingAsync();

            // 10. RFC 7748 X25519 + Noise_XX_25519_AESGCM_SHA256 + HatchProto chunked RPC loopback
            VerifyX25519AndNoiseXx();

            // 11. WindowsNodeHost commands_v2 + PermissionGate + SubscriptionStream
            await VerifyWindowsNodeHostAsync(tempDir, workspaceDir);

            // 12. Track 4: VM file transfer through a loopback Noise gateway (files.upload / files.write vm_path)
            await VerifyVmFileTransferAsync(tempDir, workspaceDir);

            // 13. Track 4: rebindable hotkeys (parse / validate / conflicts / v3.0 settings migration)
            VerifyHotkeys(tempDir);

            // 14. Track 5: live invoke loop, reconnects, audit log (loopback gateway)
            await VerifyNodeResilienceAsync(tempDir, workspaceDir);

            // 15. Track 5: tags, serve, notify, privilege and error codes
            await VerifyLocalNodeCommandsAsync(tempDir, workspaceDir);

            // 16. Track 6: session approvals and remembered command rules
            await VerifyCommandRulesAsync(tempDir, workspaceDir);

            // 17. Track 7: checkpoints, files.history and files.undo
            await VerifyCheckpointsAsync(tempDir, workspaceDir);

            // 18. Track 8 + UIA element numbering + browser extension node detection
            VerifyTrack8AndParity();

            Console.WriteLine("SELF-TEST SUITE FINISHED.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("[FAIL] " + ex.Message);
            return 1;
        }
        finally
        {
            server?.Dispose();
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static async Task<HttpResponseMessage> PostJsonAsync(HttpClient http, string path, object body)
    {
        var json = JsonSerializer.Serialize(body);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        return await http.PostAsync(path, content);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception("Assertion failed: " + message);
        }
        Console.WriteLine("[PASS] " + message);
    }

    private static void VerifyX25519AndNoiseXx()
    {
        // RFC 7748 Section 6.1 official test vectors
        byte[] alicePriv = Convert.FromHexString("77076d0a7318a57d3c16c17251b26645df4c2f87ebc0992ab177fba51db92c2a");
        byte[] alicePubExpected = Convert.FromHexString("8520f0098930a754748b7ddcb43ef75a0dbf3a0d26381af4eba4a98eaa9b4e6a");
        byte[] bobPriv = Convert.FromHexString("5dab087e624a8a4b79e17f8b83800ee66f3bb1292618b6fd1c2f8b27ff88e0eb");
        byte[] bobPubExpected = Convert.FromHexString("de9edb7d7b7dc1b4d35b61c2ece435373f8343c85b78674dadfc7e146f882b4f");
        byte[] sharedExpected = Convert.FromHexString("4a5d9d5ba4ce2de1728e3bf480350f25e07e21c947d19e3376f09b3c1e161742");

        byte[] alicePub = X25519.PublicFromPrivate(alicePriv);
        byte[] bobPub = X25519.PublicFromPrivate(bobPriv);
        Assert(alicePub.AsSpan().SequenceEqual(alicePubExpected), "X25519 RFC 7748 Alice public key matches");
        Assert(bobPub.AsSpan().SequenceEqual(bobPubExpected), "X25519 RFC 7748 Bob public key matches");

        byte[] sharedA = X25519.ScalarMult(alicePriv, bobPub);
        byte[] sharedB = X25519.ScalarMult(bobPriv, alicePub);
        Assert(sharedA.AsSpan().SequenceEqual(sharedExpected) && sharedB.AsSpan().SequenceEqual(sharedExpected),
            "X25519 RFC 7748 shared secret matches");

        // Full 3-message Noise_XX_25519_AESGCM_SHA256 handshake + multi-chunk Protobuf RPC loopback
        using var clientHs = new NoiseXxHandshake(initiator: true);
        using var serverHs = new NoiseXxHandshake(initiator: false);

        byte[] m1 = clientHs.WriteMessage1(Encoding.UTF8.GetBytes("hello-noise"));
        byte[] r1 = serverHs.ReadMessage1(m1);
        Assert(Encoding.UTF8.GetString(r1) == "hello-noise", "Noise XX msg1 decrypted by responder");

        byte[] m2 = serverHs.WriteMessage2(Encoding.UTF8.GetBytes("vm-ok"));
        byte[] r2 = clientHs.ReadMessage2(m2);
        Assert(Encoding.UTF8.GetString(r2) == "vm-ok", "Noise XX msg2 decrypted by initiator");

        byte[] m3 = clientHs.WriteMessage3(ReadOnlySpan<byte>.Empty);
        _ = serverHs.ReadMessage3(m3);
        Assert(clientHs.HandshakeHash.AsSpan().SequenceEqual(serverHs.HandshakeHash),
            "Noise XX handshake hashes match after msg3");

        var (cSend, cRecv) = clientHs.Split();
        var (sSend, sRecv) = serverHs.Split();
        using var clientTx = new NoiseTransport(cSend, cRecv);
        using var serverTx = new NoiseTransport(sSend, sRecv);

        // > 60 KB payload exercises multi-chunk NoiseFrame splitting & reassembly (48 KB chunk threshold)
        byte[] bigBody = Encoding.UTF8.GetBytes("{\"data\":\"" + new string('M', 62000) + "\"}");
        var (streamId, reqPkts) = clientTx.EncryptHttpRequest(
            HatchServiceType.Daemon,
            new HatchApplicationRequest(
                "POST",
                "/api/nodes/register",
                new[] { new HatchHeader("x-app-id", "endo-windows") },
                bigBody,
                EndBody: true));
        Assert(reqPkts.Count == 2, $"Multi-chunk NoiseFrame split 62KB request into {reqPkts.Count} packets");

        DecodedServiceFrame? decodedReq = null;
        foreach (var pkt in reqPkts)
        {
            decodedReq = serverTx.DecryptIncomingPacket(pkt, isServerEnvelope: false);
        }
        Assert(decodedReq is not null &&
               decodedReq.StreamId == streamId &&
               decodedReq.Request is not null &&
               decodedReq.Request.Path == "/api/nodes/register" &&
               decodedReq.Request.Body.Length == bigBody.Length,
            "Multi-chunk NoiseTransport decrypted & reassembled 62KB ApplicationRequest");

        var respPkts = serverTx.EncryptServiceResponse(
            streamId,
            new HatchApplicationResponse(200, new[] { new HatchHeader("content-type", "application/json") },
                Encoding.UTF8.GetBytes("{\"ok\":true}"), EndBody: true));
        var decodedResp = clientTx.DecryptIncomingPacket(respPkts[0], isServerEnvelope: true);
        Assert(decodedResp?.Response?.Status == 200 &&
               Encoding.UTF8.GetString(decodedResp.Response.Body) == "{\"ok\":true}",
            "NoiseTransport decrypted server ApplicationResponse (200 OK)");
    }

    private static async Task VerifyOtpPollingAsync()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        int requestCount = 0;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var serverTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested && requestCount < 3)
            {
                try
                {
                    using var client = await listener.AcceptTcpClientAsync(cts.Token);
                    var stream = client.GetStream();
                    var buf = new byte[4096];
                    _ = await stream.ReadAsync(buf, cts.Token);
                    requestCount++;
                    string json = requestCount == 1
                        ? "{\"ok\":true,\"status\":\"code\",\"code\":\"111111\",\"mail\":{\"mboxId\":8,\"subject\":\"Old\"}}"
                        : "{\"ok\":true,\"status\":\"code\",\"code\":\"289419\",\"mail\":{\"mboxId\":9,\"subject\":\"New\"}}";
                    byte[] body = Encoding.UTF8.GetBytes(json);
                    byte[] head = Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(head, cts.Token);
                    await stream.WriteAsync(body, cts.Token);
                }
                catch { break; }
            }
        }, cts.Token);

        try
        {
            var fresh = await AutoLoginController.WaitForNewOtpAsync(
                $"http://127.0.0.1:{port}",
                "tester@example.com",
                baselineMboxId: 8,
                TimeSpan.FromSeconds(5),
                TimeSpan.FromMilliseconds(50),
                cts.Token);
            Assert(fresh.MboxId == 9 && fresh.Code == "289419",
                "AutoLoginController skipped stale mboxId=8 and accepted fresh mboxId=9");
        }
        finally
        {
            cts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }

    private static async Task VerifyWindowsNodeHostAsync(string tempDir, string workspaceDir)
    {
        var catalog = WindowsNodeHost.BuildCommandsCatalog();
        Assert(catalog.ContainsKey("files.edit") && catalog.ContainsKey("computer.control") && catalog.ContainsKey("system.run_shell"),
            $"WindowsNodeHost catalog exposes {catalog.Count} commands_v2 entries");

        // SubscriptionStream NDJSON + SSE parsing
        var lines = new System.Collections.Generic.List<string>();
        var sub = new HatchGatewayClient.SubscriptionStream(line => lines.Add(line));
        sub.FeedBytes(Encoding.UTF8.GetBytes("data: {\"type\":\"event\",\"event\":\"client.invoke\"}\n{\"ok\":"));
        sub.FeedBytes(Encoding.UTF8.GetBytes("true}\n"));
        sub.Flush();
        Assert(lines.Count == 2 && lines[0].Contains("client.invoke") && lines[1] == "{\"ok\":true}",
            "HatchGatewayClient.SubscriptionStream assembled fragmented SSE/NDJSON records");

        ApprovalDecision nodeDecision = ApprovalDecision.Deny;
        var settings = new AppSettings
        {
            FilesPermission = PermissionLevel.ReadAndInteract,
            ExecPermission = PermissionLevel.ReadAndInteract,
            DesktopCuaPermission = PermissionLevel.ReadAndInteract,
            RequireHumanApproval = true,
            WorkspaceScopeEnabled = true,
            WorkspaceRootPath = workspaceDir,
        };
        var gate = new PermissionGate();
        await using var host = new WindowsNodeHost(tempDir, settings, gate, _ => nodeDecision);

        var (pingOk, _, _, _) = await host.ExecuteCommandAsync("ping", "{}");
        var (envOk, _, _, _) = await host.ExecuteCommandAsync("environment.describe", "{}");
        Assert(pingOk && envOk, "WindowsNodeHost ping & environment.describe succeeded");

        string subDir = Path.Combine(workspaceDir, "node_sub", "nested");
        var (mkdirOk, _, _, _) = await host.ExecuteCommandAsync("files.mkdir",
            JsonSerializer.Serialize(new { path = subDir, create_intermediates = true }));
        Assert(mkdirOk && Directory.Exists(subDir), "WindowsNodeHost files.mkdir (create_intermediates) succeeded");

        string notePath = Path.Combine(subDir, "note.txt");
        var (writeOk, _, _, _) = await host.ExecuteCommandAsync("files.write",
            JsonSerializer.Serialize(new { path = notePath, content = "alpha\nbeta\ngamma" }));
        Assert(writeOk, "WindowsNodeHost files.write succeeded");

        var (editOk, _, _, _) = await host.ExecuteCommandAsync("files.edit",
            JsonSerializer.Serialize(new { path = notePath, old_text = "beta", new_text = "BETA_UPDATED" }));
        Assert(editOk && File.ReadAllText(notePath).Contains("BETA_UPDATED"),
            "WindowsNodeHost files.edit replaced exact snippet");

        var (editMissingOk, _, _, _) = await host.ExecuteCommandAsync("files.edit",
            JsonSerializer.Serialize(new { path = notePath, old_text = "nonexistent", new_text = "x" }));
        Assert(!editMissingOk, "WindowsNodeHost files.edit rejected missing snippet");

        var (readOk, readPayload, _, _) = await host.ExecuteCommandAsync("files.read",
            JsonSerializer.Serialize(new { path = notePath, offset = 1, limit = 10 }));
        Assert(readOk && JsonSerializer.Serialize(readPayload).Contains("BETA_UPDATED"),
            "WindowsNodeHost files.read returned updated content");

        // Sensitive credential path & Workspace Scope enforcement
        var (sshOk, _, sshErrCode, _) = await host.ExecuteCommandAsync("files.read", "{\"path\":\"~/.ssh/id_rsa\"}");
        Assert(!sshOk && sshErrCode == "permission_denied", "WindowsNodeHost rejected ~/.ssh credential path");

        var (winIniOk, _, winIniErrCode, _) = await host.ExecuteCommandAsync("files.read", "{\"path\":\"C:\\\\Windows\\\\win.ini\"}");
        Assert(!winIniOk && winIniErrCode == "permission_denied", "WindowsNodeHost enforced Workspace Scope");

        // Human approval gate on system.run_shell
        nodeDecision = ApprovalDecision.Deny;
        var (shellDenyOk, _, shellDenyCode, _) = await host.ExecuteCommandAsync("system.run_shell",
            "{\"script\":\"Write-Output 'win-node-ok'\"}");
        Assert(!shellDenyOk && shellDenyCode == "permission_denied",
            "WindowsNodeHost blocked system.run_shell on Human Approval Deny");

        nodeDecision = ApprovalDecision.AllowOnce;
        var (shellAllowOk, shellPayload, _, _) = await host.ExecuteCommandAsync("system.run_shell",
            "{\"script\":\"Write-Output 'win-node-ok'\"}");
        Assert(shellAllowOk && JsonSerializer.Serialize(shellPayload).Contains("win-node-ok"),
            "WindowsNodeHost executed system.run_shell on Human Approval AllowOnce");

        var (cuaObjOk, _, _, _) = await host.ExecuteCommandAsync("computer.control",
            "{\"action\":\"mouse_move\",\"coordinate\":{\"x\":500,\"y\":500}}");
        Assert(cuaObjOk, "WindowsNodeHost computer.control accepts {x, y} object coordinates");

        // computer.control wait
        var (cuaOk, _, _, _) = await host.ExecuteCommandAsync("computer.control",
            "{\"action\":\"wait\",\"duration\":0.05}");
        Assert(cuaOk, "WindowsNodeHost computer.control (wait) succeeded");

        // Action names the live Muse agent uses map onto WinCUA's names (seen live: "click" was rejected).
        static string Canonical(string json)
        {
            using var doc = JsonDocument.Parse(json);
            return WinCuaEngine.CanonicalAction(doc.RootElement);
        }
        Assert(Canonical("{\"action\":\"click\"}") == "left_click" &&
               Canonical("{\"action\":\"click\",\"button\":\"right\"}") == "right_click" &&
               Canonical("{\"action\":\"click\",\"click_count\":2}") == "double_click" &&
               Canonical("{\"action\":\"Hover\"}") == "mouse_move" &&
               Canonical("{\"action\":\"drag\"}") == "left_click_drag" &&
               Canonical("{\"action\":\"hotkey\"}") == "key" &&
               Canonical("{\"action\":\"left_click\"}") == "left_click",
            "computer.control maps click / button / click_count / hover / drag / hotkey onto WinCUA actions");
        var (sleepOk, _, _, _) = await host.ExecuteCommandAsync("computer.control", "{\"action\":\"sleep\",\"duration\":0.05}");
        var (bogusOk, _, _, bogusMsg) = await host.ExecuteCommandAsync("computer.control", "{\"action\":\"teleport\"}");
        Assert(sleepOk && !bogusOk && (bogusMsg ?? "").Contains("left_click"),
            "An alias runs (sleep → wait); an unknown action is rejected with the list of supported ones");
    }

    private static void VerifyTrack8AndParity()
    {
        // 1) LocalTaskRunner event parsing
        var evDelta = LocalTaskRunner.ParseEventLine("{\"event\":\"delta.text_delta\",\"payload\":{\"delta\":\"hello \"}}");
        Assert(evDelta.Kind == "delta" && evDelta.Text == "hello " && !evDelta.IsTerminal,
            "LocalTaskRunner parses delta.text_* events");
        var evTool = LocalTaskRunner.ParseEventLine("{\"event\":\"delta.tool_call\",\"payload\":{\"tool_name\":\"files.write\",\"status\":\"running\"}}");
        Assert(evTool.Kind == "tool" && evTool.Text.Contains("files.write"),
            "LocalTaskRunner parses delta.tool_* events");
        var evStatus = LocalTaskRunner.ParseEventLine("{\"event\":\"task.status\",\"payload\":{\"status\":\"completed\"}}");
        Assert(evStatus.Kind == "status" && evStatus.IsTerminal,
            "LocalTaskRunner parses terminal task.status events");

        // 2) Paired nodes & official Chrome/Edge extension detection
        byte[] nodesJson = System.Text.Encoding.UTF8.GetBytes("""
            {"nodes":[
              {"node_id":"android-1","display_name":"SM-G996U1","platform":"android","status":"offline"},
              {"node_id":"ext-1","display_name":"Muse Chrome Extension","platform":"chrome-extension","online":true}
            ]}
            """);
        var parsedNodes = WindowsNodeHost.ParsePairedNodes(nodesJson);
        Assert(parsedNodes.Count == 2 &&
               !WindowsNodeHost.IsBrowserExtensionNode(parsedNodes[0]) &&
               WindowsNodeHost.IsBrowserExtensionNode(parsedNodes[1]),
            "WindowsNodeHost detects official Chrome/Edge browser extension nodes");

        // 3) UIA observation_tree normalization & click_element resolution
        int[] norm = UiAutomationTree.NormalizeCenter(950, 530, 20, 20, 1920, 1080);
        Assert(norm[0] == 500 && norm[1] == 500,
            "UiAutomationTree normalizes element center to 0..1000");

        var obs = new UiObservationResult(
            "obs-test",
            "Test Window",
            "notepad",
            1920,
            1080,
            new[]
            {
                new ObservedUiElement(1, "Save", "Button", "btnSave", 100, 100, 80, 30, new[] { 73, 107 }),
                new ObservedUiElement(2, "Cancel", "Button", "btnCancel", 200, 100, 80, 30, new[] { 125, 107 }),
            });
        UiAutomationTree.SetLastObservation(obs);
        var byNum = UiAutomationTree.ResolveElement(2, null);
        var byLabel = UiAutomationTree.ResolveElement(null, "save");
        Assert(byNum?.Name == "Cancel" && byLabel?.ElementNumber == 1,
            "UiAutomationTree resolves click_element by element_number and case-insensitive label");

        // 4) Non-ASCII node-id.txt is rejected and regenerated as ASCII
        string nodeIdDir = Path.Combine(Path.GetTempPath(), "MuseSelfTestNodeId_" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(nodeIdDir);
        try
        {
            File.WriteAllText(Path.Combine(nodeIdDir, "node-id.txt"), "win-示例主机-1234abcd");
            var tmpHost = new WindowsNodeHost(nodeIdDir, new AppSettings(), new PermissionGate());
            Assert(WindowsNodeHost.IsValidNodeId(tmpHost.NodeId) && tmpHost.NodeId != "win-示例主机-1234abcd",
                "WindowsNodeHost regenerates non-ASCII node-id.txt into valid ASCII node_id");
        }
        finally
        {
            try { Directory.Delete(nodeIdDir, true); } catch { }
        }
    }
}
