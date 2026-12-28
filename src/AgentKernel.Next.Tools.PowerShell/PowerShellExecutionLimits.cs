namespace AgentKernel.Next.Tools.PowerShell;

public static class PowerShellExecutionLimits
{
    public const int MaximumCommandLength = 16_384;
    public const int MinimumTimeoutSeconds = 1;
    public const int DefaultTimeoutSeconds = 30;
    public const int MaximumTimeoutSeconds = 300;
    public const int MinimumOutputChars = 1;
    public const int DefaultMaxOutputChars = 12_000;
    public const int MaximumOutputChars = 64_000;
}
