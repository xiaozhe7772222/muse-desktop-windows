using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;

namespace MuseDesktop;

public enum CommandRuleDecision
{
    AlwaysAllow,
    AlwaysDeny,
}

/// <summary>
/// A remembered answer for one device command, like the Mac "always allow / always deny" policy
/// levels. <see cref="Program"/> narrows a system.run rule to one executable (e.g. git.exe).
/// Rules never override a capability that is Off or Read-Only.
/// </summary>
public sealed class CommandRule
{
    public string Command { get; set; } = "";
    public string? Program { get; set; }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public CommandRuleDecision Decision { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;

    public string Target => string.IsNullOrEmpty(Program) ? Command : $"{Command} · {Program}";

    public string Describe() =>
        $"{Target} — {(Decision == CommandRuleDecision.AlwaysAllow ? "始终允许" : "始终拒绝")} ({CreatedAt.ToLocalTime():yyyy-MM-dd HH:mm})";
}

/// <summary>Finds, adds and removes <see cref="CommandRule"/>s in <see cref="AppSettings.CommandRules"/>.</summary>
public static class CommandRules
{
    private static readonly object Sync = new();

    /// <summary>
    /// The rule for a command: one naming the program wins over a command-wide rule.
    /// </summary>
    public static CommandRule? Find(AppSettings settings, string command, string? program)
    {
        lock (Sync)
        {
            var forCommand = settings.CommandRules
                .Where(r => r.Command.Equals(command, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (!string.IsNullOrEmpty(program))
            {
                var exact = forCommand.FirstOrDefault(r => string.Equals(r.Program, program, StringComparison.OrdinalIgnoreCase));
                if (exact is not null) return exact;
            }
            return forCommand.FirstOrDefault(r => string.IsNullOrEmpty(r.Program));
        }
    }

    /// <summary>Adds a rule, replacing any rule for the same command and program.</summary>
    public static CommandRule Set(AppSettings settings, string command, string? program, CommandRuleDecision decision)
    {
        lock (Sync)
        {
            string? normalizedProgram = string.IsNullOrWhiteSpace(program) ? null : NormalizeProgram(program);
            settings.CommandRules.RemoveAll(r =>
                r.Command.Equals(command, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(r.Program, normalizedProgram, StringComparison.OrdinalIgnoreCase));
            var rule = new CommandRule { Command = command, Program = normalizedProgram, Decision = decision };
            settings.CommandRules.Add(rule);
            return rule;
        }
    }

    public static void Remove(AppSettings settings, CommandRule rule)
    {
        lock (Sync)
        {
            settings.CommandRules.Remove(rule);
        }
    }

    public static IReadOnlyList<CommandRule> Snapshot(AppSettings settings)
    {
        lock (Sync)
        {
            return settings.CommandRules.ToArray();
        }
    }

    /// <summary>"C:\Tools\Git.EXE" and "git" both become "git.exe", so rules match however the program is named.</summary>
    public static string NormalizeProgram(string program)
    {
        string name = Path.GetFileName(program.Trim().Trim('"')).ToLowerInvariant();
        return Path.HasExtension(name) ? name : name + ".exe";
    }
}
