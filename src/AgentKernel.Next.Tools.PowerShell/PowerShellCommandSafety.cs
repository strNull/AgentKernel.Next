using System.Text.RegularExpressions;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Tools.PowerShell;

public interface IPowerShellCommandSafetyClassifier
{
    PowerShellCommandSafetyAssessment Assess(string command);
}

public sealed record PowerShellCommandSafetyAssessment(
    ToolRiskLevel RiskLevel,
    string Reason,
    string? Category = null,
    string? MatchedPattern = null);

public sealed record PowerShellToolExecutionOptions(
    ToolRiskLevel? BlockAtOrAboveRiskLevel = ToolRiskLevel.High,
    IReadOnlyList<string>? AllowedFileSystemRoots = null)
{
    public static PowerShellToolExecutionOptions Default { get; } = new();

    public bool ShouldBlock(ToolRiskLevel riskLevel)
    {
        return BlockAtOrAboveRiskLevel is not null &&
               riskLevel >= BlockAtOrAboveRiskLevel.Value;
    }
}

public sealed class PowerShellCommandSafetyClassifier : IPowerShellCommandSafetyClassifier
{
    private static readonly IReadOnlyList<CommandRiskRule> CriticalRules = new[]
    {
        new CommandRiskRule(
            new Regex(@"\b(Format-Volume|Clear-Disk|Initialize-Disk|Remove-Partition|Remove-Disk|Reset-PhysicalDisk)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
            "disk-administration",
            "Command can modify or destroy disk or volume state."),
        new CommandRiskRule(
            new Regex(@"\b(Set-ExecutionPolicy)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
            "execution-policy",
            "Command changes PowerShell execution policy."),
        new CommandRiskRule(
            new Regex(@"\b(Invoke-Expression|iex)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
            "dynamic-code-execution",
            "Command evaluates dynamic script text."),
        new CommandRiskRule(
            new Regex(@"\b(Remove-Item|rm|del|erase|rmdir|rd)\b[\s\S]*?(-Recurse|-Force|/s|/q)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
            "destructive-delete",
            "Command performs recursive or forced deletion."),
        new CommandRiskRule(
            new Regex(@"\b(Start-Process)\b[\s\S]*?(-Verb\s+RunAs)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
            "elevation",
            "Command requests elevated process execution."),
        new CommandRiskRule(
            new Regex(@"\b(New-LocalUser|Remove-LocalUser|Add-LocalGroupMember|Remove-LocalGroupMember|net\s+user|net\s+localgroup)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
            "account-administration",
            "Command changes local user or group state."),
        new CommandRiskRule(
            new Regex(@"\b(bcdedit|reg\s+add|reg\s+delete|reg\s+import)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
            "system-configuration",
            "Command changes boot or registry configuration.")
    };

    private static readonly IReadOnlyList<CommandRiskRule> HighRules = new[]
    {
        new CommandRiskRule(
            new Regex(@"\b(Remove-Item|rm|del|erase|rmdir|rd)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
            "delete",
            "Command deletes file system items."),
        new CommandRiskRule(
            new Regex(@"\b(Start-Process|Stop-Process|Restart-Service|Stop-Service|Set-Service)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
            "process-or-service",
            "Command starts, stops, or changes local process/service state."),
        new CommandRiskRule(
            new Regex(@"\b(winget|choco|scoop|msiexec)\b[\s\S]*?\b(install|uninstall|upgrade|remove)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
            "package-management",
            "Command installs, removes, or upgrades software.")
    };

    public PowerShellCommandSafetyAssessment Assess(string command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return new PowerShellCommandSafetyAssessment(
                ToolRiskLevel.Low,
                "Command is empty or whitespace.",
                "empty");
        }

        foreach (CommandRiskRule rule in CriticalRules)
        {
            Match match = rule.Pattern.Match(command);
            if (match.Success)
            {
                return new PowerShellCommandSafetyAssessment(
                    ToolRiskLevel.Critical,
                    rule.Reason,
                    rule.Category,
                    match.Value);
            }
        }

        foreach (CommandRiskRule rule in HighRules)
        {
            Match match = rule.Pattern.Match(command);
            if (match.Success)
            {
                return new PowerShellCommandSafetyAssessment(
                    ToolRiskLevel.High,
                    rule.Reason,
                    rule.Category,
                    match.Value);
            }
        }

        return new PowerShellCommandSafetyAssessment(
            ToolRiskLevel.Low,
            "No high-risk PowerShell pattern was detected.",
            "general");
    }

    private sealed record CommandRiskRule(
        Regex Pattern,
        string Category,
        string Reason);
}
