using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace MuseDesktop;

/// <summary>Track 6 checks: session approvals and remembered "always allow / always deny" command rules.</summary>
internal static partial class SelfTest
{
    private static async Task VerifyCommandRulesAsync(string tempDir, string workspaceDir)
    {
        string rulesDir = Path.Combine(tempDir, "rules");
        Directory.CreateDirectory(rulesDir);
        var settings = new AppSettings
        {
            FilesPermission = PermissionLevel.ReadAndInteract,
            ExecPermission = PermissionLevel.ReadAndInteract,
            RequireHumanApproval = true,
            WorkspaceScopeEnabled = true,
            WorkspaceRootPath = workspaceDir,
        };
        settings.Normalize();

        var gate = new PermissionGate();
        int prompts = 0;
        ApprovalRequest? lastRequest = null;
        var answer = ApprovalDecision.Deny;
        await using var host = new WindowsNodeHost(rulesDir, settings, gate, req =>
        {
            prompts++;
            lastRequest = req;
            return answer;
        });
        const string shellEcho = "{\"script\":\"Write-Output 'rule-ok'\"}";

        answer = ApprovalDecision.AllowSession;
        var (session1, _, _, _) = await host.ExecuteCommandAsync("system.run_shell", shellEcho);
        var (session2, _, _, _) = await host.ExecuteCommandAsync("system.run_shell", shellEcho);
        Assert(session1 && session2 && prompts == 1,
            $"\"Allow for this session\" stops further prompts for that node command (prompts {prompts})");
        gate.ClearSessionApprovals();

        prompts = 0;
        answer = ApprovalDecision.AlwaysAllow;
        var (always1, payload1, _, _) = await host.ExecuteCommandAsync("system.run_shell", shellEcho);
        var (always2, _, _, _) = await host.ExecuteCommandAsync("system.run_shell", shellEcho);
        var reloaded = AppSettings.Load(rulesDir);
        Assert(always1 && always2 && prompts == 1 && Ser(payload1).Contains("rule-ok") &&
               lastRequest is { OfferPersistentRule: true, RuleTarget: "system.run_shell" } &&
               reloaded.CommandRules.Any(r => r.Command == "system.run_shell" && r.Decision == CommandRuleDecision.AlwaysAllow),
            $"A remembered allow is saved to settings.json and skips later prompts (prompts {prompts})");

        settings.ExecPermission = PermissionLevel.Off;
        var (offOk, _, offCode, _) = await host.ExecuteCommandAsync("system.run_shell", shellEcho);
        settings.ExecPermission = PermissionLevel.ReadAndInteract;
        Assert(!offOk && offCode == "permission_denied", "A capability turned Off still wins over a saved allow rule");

        var listDeny = CommandRules.Set(settings, "files.list", null, CommandRuleDecision.AlwaysDeny);
        prompts = 0;
        var (listOk, _, listCode, listMsg) = await host.ExecuteCommandAsync("files.list", Ser(new { path = workspaceDir }));
        CommandRules.Remove(settings, listDeny);
        Assert(!listOk && listCode == "permission_denied" && (listMsg ?? "").Contains("saved rule") && prompts == 0,
            "A saved deny blocks even a low-risk command, without prompting");

        CommandRules.Set(settings, "system.run", @"C:\Windows\System32\CMD.EXE", CommandRuleDecision.AlwaysAllow);
        prompts = 0;
        answer = ApprovalDecision.Deny;
        var (cmdOk, cmdPayload, _, _) = await host.ExecuteCommandAsync("system.run",
            Ser(new { program = "cmd", args = "/c echo prog-rule-ok" }));
        int promptsAfterCmd = prompts;
        var (whereOk, _, whereCode, _) = await host.ExecuteCommandAsync("system.run", Ser(new { program = "where.exe", args = "cmd" }));
        Assert(cmdOk && Ser(cmdPayload).Contains("prog-rule-ok") && promptsAfterCmd == 0 &&
               !whereOk && whereCode == "permission_denied" && prompts == 1,
            "A system.run rule applies to its program only (cmd.exe allowed, where.exe still asked)");

        prompts = 0;
        answer = ApprovalDecision.AlwaysDeny;
        var (deny1, _, _, _) = await host.ExecuteCommandAsync("system.run", Ser(new { program = "whoami.exe" }));
        var (deny2, _, _, deny2Msg) = await host.ExecuteCommandAsync("system.run", Ser(new { program = "whoami" }));
        bool saved = CommandRules.Find(settings, "system.run", "whoami.exe")?.Decision == CommandRuleDecision.AlwaysDeny;
        Assert(!deny1 && !deny2 && prompts == 1 && saved && (deny2Msg ?? "").Contains("saved rule"),
            "A remembered deny is saved and blocks the same program without asking again");

        var bridgeGate = new PermissionGate();
        bool bridgeDenied = false;
        try
        {
            using var body = JsonDocument.Parse("{\"script\":\"Write-Output x\"}");
            bridgeGate.CheckEndpoint(settings, "/exec/powershell", body.RootElement, _ => ApprovalDecision.AlwaysDeny);
        }
        catch (PermissionDeniedException)
        {
            bridgeDenied = true;
        }
        Assert(bridgeDenied, "Bridge endpoints treat a remembered deny as deny");
    }
}
