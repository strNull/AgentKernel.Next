using System.Diagnostics;
using System.Text;
using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Tools.PowerShell;
using Microsoft.Extensions.Logging;

namespace AgentKernel.Next.Core.Tests;

public sealed class PowerShellToolExecutorTests
{
    private static readonly TimeSpan ProcessStartupTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ExecutionSettlementTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ProcessExitTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task ExecuteAsync_WritesReadsAndListsTextFile()
    {
        using ILoggerFactory loggerFactory = TestLogging.CreateLoggerFactory();

        string root = CreateTempDirectory();
        try
        {
            PowerShellToolExecutor executor = new(
                loggerFactory.CreateLogger<PowerShellToolExecutor>());
            ToolExecutionContext context = CreateContext();
            string filePath = Path.Combine(root, "notes.txt");

            ToolResult writeResult = await executor.ExecuteAsync(
                new ToolCall(
                    "call-write",
                    PowerShellToolIds.WriteTextFile,
                    JsonSerializer.Serialize(new { path = filePath, content = "hello kernel", overwrite = true })),
                context);

            ToolResult readResult = await executor.ExecuteAsync(
                new ToolCall(
                    "call-read",
                    PowerShellToolIds.ReadTextFile,
                    JsonSerializer.Serialize(new { path = filePath })),
                context);

            ToolResult listResult = await executor.ExecuteAsync(
                new ToolCall(
                    "call-list",
                    PowerShellToolIds.ListFileSystem,
                    JsonSerializer.Serialize(new { path = root })),
                context);

            Assert.True(writeResult.Success);
            ToolExecutionArtifact artifact = Assert.Single(writeResult.Artifacts ?? Array.Empty<ToolExecutionArtifact>());
            Assert.Equal("file", artifact.Kind);
            Assert.Equal(filePath, artifact.Uri);
            Assert.True(readResult.Success);
            Assert.Equal("hello kernel", readResult.Output);
            Assert.False(readResult.OutputTruncated);
            Assert.True(listResult.Success);
            Assert.Contains("notes.txt", listResult.Output, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [WindowsFact]
    public async Task ExecuteAsync_ReturnsProcessExecutionDetails()
    {
        using ILoggerFactory loggerFactory = TestLogging.CreateLoggerFactory();

        PowerShellToolExecutor executor = new(
            loggerFactory.CreateLogger<PowerShellToolExecutor>());

        ToolResult result = await executor.ExecuteAsync(
            new ToolCall(
                "call-powershell",
                PowerShellToolIds.ExecutePowerShell,
                JsonSerializer.Serialize(new
                {
                    command = "[Console]::Out.WriteLine('stdout-value'); [Console]::Error.WriteLine('stderr-value'); exit 7",
                    timeoutSeconds = 5
                })),
            CreateContext());

        Assert.False(result.Success);
        Assert.Equal(7, result.ExitCode);
        Assert.Equal(ToolExecutionFailureKind.ProcessFailed, result.FailureKind);
        Assert.Contains("stdout-value", result.StandardOutput);
        Assert.Contains("stderr-value", result.StandardError);
        Assert.Contains("stderr-value", result.Error);
        Assert.NotNull(result.StartedAtUtc);
        Assert.NotNull(result.CompletedAtUtc);
        Assert.True(result.Duration >= TimeSpan.Zero);
    }

    [WindowsFact]
    public async Task ExecuteAsync_TruncatesPowerShellOutput()
    {
        using ILoggerFactory loggerFactory = TestLogging.CreateLoggerFactory();

        PowerShellToolExecutor executor = new(
            loggerFactory.CreateLogger<PowerShellToolExecutor>());

        ToolResult result = await executor.ExecuteAsync(
            new ToolCall(
                "call-truncate",
                PowerShellToolIds.ExecutePowerShell,
                JsonSerializer.Serialize(new
                {
                    command = "Write-Output 'abcdefghijklmnop'",
                    maxOutputChars = 5,
                    timeoutSeconds = 5
                })),
            CreateContext());

        Assert.True(result.Success);
        Assert.True(result.OutputTruncated);
        Assert.StartsWith("abcde", result.Output, StringComparison.Ordinal);
        Assert.Contains("[truncated]", result.Output, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("abcdefghijklmnop", result.StandardOutput);
    }

    [WindowsFact]
    public async Task CallerCancellation_KillsEntireProcessTree()
    {
        using ILoggerFactory loggerFactory = TestLogging.CreateLoggerFactory();
        using CancellationTokenSource callerCts = new();
        string root = CreateTempDirectory();
        string parentPidPath = Path.Combine(root, "parent.pid");
        string childPidPath = Path.Combine(root, "child.pid");
        Process? parentProcess = null;
        Process? childProcess = null;

        try
        {
            PowerShellToolExecutor executor = new(
                loggerFactory.CreateLogger<PowerShellToolExecutor>());
            Task<ToolResult> execution = executor.ExecuteAsync(
                new ToolCall(
                    "call-caller-cancellation",
                    PowerShellToolIds.ExecutePowerShell,
                    JsonSerializer.Serialize(new
                    {
                        command = CreateLongRunningProcessTreeCommand(parentPidPath, childPidPath),
                        timeoutSeconds = PowerShellExecutionLimits.DefaultTimeoutSeconds
                    })),
                CreateContext(),
                callerCts.Token);

            (parentProcess, childProcess) = await WaitForProcessTreeAsync(parentPidPath, childPidPath);
            Task parentExit = parentProcess.WaitForExitAsync();
            Task childExit = childProcess.WaitForExitAsync();

            callerCts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                async () => await execution.WaitAsync(ExecutionSettlementTimeout));
            await Task.WhenAll(parentExit, childExit).WaitAsync(ProcessExitTimeout);

            Assert.True(parentProcess.HasExited);
            Assert.True(childProcess.HasExited);
        }
        finally
        {
            callerCts.Cancel();
            await CleanupProcessAsync(childProcess, childPidPath);
            await CleanupProcessAsync(parentProcess, parentPidPath);
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public async Task CommandAboveMaximum_IsRejected()
    {
        using ILoggerFactory loggerFactory = TestLogging.CreateLoggerFactory();
        PowerShellToolExecutor executor = new(
            loggerFactory.CreateLogger<PowerShellToolExecutor>());

        ToolResult result = await executor.ExecuteAsync(
            new ToolCall(
                "call-command-above-maximum",
                PowerShellToolIds.ExecutePowerShell,
                JsonSerializer.Serialize(new
                {
                    command = new string('x', PowerShellExecutionLimits.MaximumCommandLength + 1)
                })),
            CreateContext());

        AssertInvalidArgument(result, "command");
    }

    [Fact]
    public async Task TimeoutAboveMaximum_IsRejected()
    {
        using ILoggerFactory loggerFactory = TestLogging.CreateLoggerFactory();
        PowerShellToolExecutor executor = new(
            loggerFactory.CreateLogger<PowerShellToolExecutor>());

        ToolResult result = await executor.ExecuteAsync(
            new ToolCall(
                "call-timeout-above-maximum",
                PowerShellToolIds.ExecutePowerShell,
                JsonSerializer.Serialize(new
                {
                    command = "Write-Output 'must-not-run'",
                    timeoutSeconds = PowerShellExecutionLimits.MaximumTimeoutSeconds + 1
                })),
            CreateContext());

        AssertInvalidArgument(result, "timeoutSeconds");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task TimeoutBelowMinimum_IsRejected(int timeoutSeconds)
    {
        using ILoggerFactory loggerFactory = TestLogging.CreateLoggerFactory();
        PowerShellToolExecutor executor = new(
            loggerFactory.CreateLogger<PowerShellToolExecutor>());

        ToolResult result = await executor.ExecuteAsync(
            new ToolCall(
                "call-timeout-below-minimum",
                PowerShellToolIds.ExecutePowerShell,
                JsonSerializer.Serialize(new
                {
                    command = "Write-Output 'must-not-run'",
                    timeoutSeconds
                })),
            CreateContext());

        AssertInvalidArgument(result, "timeoutSeconds");
    }

    [Fact]
    public async Task MaxOutputAboveMaximum_IsRejected()
    {
        using ILoggerFactory loggerFactory = TestLogging.CreateLoggerFactory();
        PowerShellToolExecutor executor = new(
            loggerFactory.CreateLogger<PowerShellToolExecutor>());

        ToolResult result = await executor.ExecuteAsync(
            new ToolCall(
                "call-output-above-maximum",
                PowerShellToolIds.ExecutePowerShell,
                JsonSerializer.Serialize(new
                {
                    command = "Write-Output 'must-not-run'",
                    maxOutputChars = PowerShellExecutionLimits.MaximumOutputChars + 1
                })),
            CreateContext());

        AssertInvalidArgument(result, "maxOutputChars");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task MaxOutputNotPositive_IsRejected(int maxOutputChars)
    {
        using ILoggerFactory loggerFactory = TestLogging.CreateLoggerFactory();
        PowerShellToolExecutor executor = new(
            loggerFactory.CreateLogger<PowerShellToolExecutor>());

        ToolResult result = await executor.ExecuteAsync(
            new ToolCall(
                "call-output-not-positive",
                PowerShellToolIds.ExecutePowerShell,
                JsonSerializer.Serialize(new
                {
                    command = "Write-Output 'must-not-run'",
                    maxOutputChars
                })),
            CreateContext());

        AssertInvalidArgument(result, "maxOutputChars");
    }

    [WindowsFact]
    public async Task LargeStdout_IsBoundedAndMarkedTruncated()
    {
        using ILoggerFactory loggerFactory = TestLogging.CreateLoggerFactory();
        PowerShellToolExecutor executor = new(
            loggerFactory.CreateLogger<PowerShellToolExecutor>());
        int emittedChars = PowerShellExecutionLimits.MaximumOutputChars + 65_536;

        ToolResult result = await executor.ExecuteAsync(
            new ToolCall(
                "call-large-stdout",
                PowerShellToolIds.ExecutePowerShell,
                JsonSerializer.Serialize(new
                {
                    command = $"[Console]::Out.Write('o' * {emittedChars})",
                    timeoutSeconds = 10,
                    maxOutputChars = PowerShellExecutionLimits.MaximumOutputChars
                })),
            CreateContext()).WaitAsync(ExecutionSettlementTimeout);

        Assert.True(result.Success);
        Assert.NotNull(result.StandardOutput);
        Assert.Equal(PowerShellExecutionLimits.MaximumOutputChars, result.StandardOutput.Length);
        Assert.True(result.OutputTruncated);
    }

    [WindowsFact]
    public async Task LargeStderr_IsBoundedAndMarkedTruncated()
    {
        using ILoggerFactory loggerFactory = TestLogging.CreateLoggerFactory();
        PowerShellToolExecutor executor = new(
            loggerFactory.CreateLogger<PowerShellToolExecutor>());
        int emittedChars = PowerShellExecutionLimits.MaximumOutputChars + 65_536;

        ToolResult result = await executor.ExecuteAsync(
            new ToolCall(
                "call-large-stderr",
                PowerShellToolIds.ExecutePowerShell,
                JsonSerializer.Serialize(new
                {
                    command = $"[Console]::Out.Write('ok'); [Console]::Error.Write('e' * {emittedChars})",
                    timeoutSeconds = 10,
                    maxOutputChars = PowerShellExecutionLimits.MaximumOutputChars
                })),
            CreateContext()).WaitAsync(ExecutionSettlementTimeout);

        Assert.True(result.Success, $"Large stderr failed. Kind={result.FailureKind}, Code={result.Code}, Duration={result.Duration}.");
        Assert.Equal("ok", result.Output);
        Assert.NotNull(result.StandardError);
        Assert.Equal(PowerShellExecutionLimits.MaximumOutputChars, result.StandardError.Length);
        Assert.True(result.OutputTruncated);
    }

    [WindowsFact]
    public async Task ExistingTimeoutStillTerminatesProcessTree()
    {
        using ILoggerFactory loggerFactory = TestLogging.CreateLoggerFactory();
        using CancellationTokenSource callerCts = new();
        string root = CreateTempDirectory();
        string parentPidPath = Path.Combine(root, "parent.pid");
        string childPidPath = Path.Combine(root, "child.pid");
        Process? parentProcess = null;
        Process? childProcess = null;

        try
        {
            PowerShellToolExecutor executor = new(
                loggerFactory.CreateLogger<PowerShellToolExecutor>());
            Task<ToolResult> execution = executor.ExecuteAsync(
                new ToolCall(
                    "call-timeout-process-tree",
                    PowerShellToolIds.ExecutePowerShell,
                    JsonSerializer.Serialize(new
                    {
                        command = CreateLongRunningProcessTreeCommand(parentPidPath, childPidPath),
                        timeoutSeconds = 5
                    })),
                CreateContext(),
                callerCts.Token);

            (parentProcess, childProcess) = await WaitForProcessTreeAsync(parentPidPath, childPidPath);
            Task parentExit = parentProcess.WaitForExitAsync();
            Task childExit = childProcess.WaitForExitAsync();

            ToolResult result = await execution.WaitAsync(ExecutionSettlementTimeout);
            await Task.WhenAll(parentExit, childExit).WaitAsync(ProcessExitTimeout);

            Assert.False(result.Success);
            Assert.Equal(ToolExecutionFailureKind.Timeout, result.FailureKind);
            Assert.True(parentProcess.HasExited);
            Assert.True(childProcess.HasExited);
        }
        finally
        {
            callerCts.Cancel();
            await CleanupProcessAsync(childProcess, childPidPath);
            await CleanupProcessAsync(parentProcess, parentPidPath);
            DeleteTempDirectory(root);
        }
    }

    [WindowsFact]
    public async Task NormalSmallOutput_RemainsUnchanged()
    {
        using ILoggerFactory loggerFactory = TestLogging.CreateLoggerFactory();
        PowerShellToolExecutor executor = new(
            loggerFactory.CreateLogger<PowerShellToolExecutor>());

        ToolResult result = await executor.ExecuteAsync(
            new ToolCall(
                "call-normal-small-output",
                PowerShellToolIds.ExecutePowerShell,
                JsonSerializer.Serialize(new
                {
                    command = "[Console]::Out.Write('stdout-value'); [Console]::Error.Write('stderr-value')",
                    timeoutSeconds = 5
                })),
            CreateContext()).WaitAsync(ExecutionSettlementTimeout);

        Assert.True(result.Success);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(ToolExecutionFailureKind.None, result.FailureKind);
        Assert.Equal("stdout-value", result.Output);
        Assert.Equal("stdout-value", result.StandardOutput);
        Assert.Equal("stderr-value", result.StandardError);
        Assert.False(result.OutputTruncated);
    }

    [Fact]
    public async Task ExecuteAsync_BlocksCriticalPowerShellCommandBeforeProcessStart()
    {
        using ILoggerFactory loggerFactory = TestLogging.CreateLoggerFactory();

        PowerShellToolExecutor executor = new(
            loggerFactory.CreateLogger<PowerShellToolExecutor>());

        ToolResult result = await executor.ExecuteAsync(
            new ToolCall(
                "call-blocked",
                PowerShellToolIds.ExecutePowerShell,
                JsonSerializer.Serialize(new
                {
                    command = "Remove-Item -Path C:\\ -Recurse -Force",
                    timeoutSeconds = 5
                })),
            CreateContext());

        Assert.False(result.Success);
        Assert.Equal(ToolExecutionFailureKind.PermissionDenied, result.FailureKind);
        Assert.Contains("blocked by safety policy", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Null(result.ExitCode);
        Assert.Equal("blocked", result.Metadata?["powershellSafetyDecision"]);
        Assert.Equal(ToolRiskLevel.Critical.ToString(), result.Metadata?["powershellRiskLevel"]);
        Assert.Equal("destructive-delete", result.Metadata?["powershellRiskCategory"]);
    }

    [Fact]
    public async Task ExecuteAsync_BlocksHighRiskPowerShellCommandByDefault()
    {
        using ILoggerFactory loggerFactory = TestLogging.CreateLoggerFactory();

        PowerShellToolExecutor executor = new(
            loggerFactory.CreateLogger<PowerShellToolExecutor>());

        ToolResult result = await executor.ExecuteAsync(
            new ToolCall(
                "call-blocked-high",
                PowerShellToolIds.ExecutePowerShell,
                JsonSerializer.Serialize(new
                {
                    command = "Remove-Item -Path C:\\temp\\agentkernel-test.txt",
                    timeoutSeconds = 5
                })),
            CreateContext());

        Assert.False(result.Success);
        Assert.Equal(ToolExecutionFailureKind.PermissionDenied, result.FailureKind);
        Assert.Null(result.ExitCode);
        Assert.Equal("blocked", result.Metadata?["powershellSafetyDecision"]);
        Assert.Equal(ToolRiskLevel.High.ToString(), result.Metadata?["powershellRiskLevel"]);
        Assert.Equal("delete", result.Metadata?["powershellRiskCategory"]);
    }

    [WindowsFact]
    public async Task ExecuteAsync_AllowsHighRiskPowerShellCommandWhenPolicyExplicitlyLowersBlockThreshold()
    {
        using ILoggerFactory loggerFactory = TestLogging.CreateLoggerFactory();

        string root = CreateTempDirectory();
        try
        {
            string filePath = Path.Combine(root, "delete-me.txt");
            await File.WriteAllTextAsync(filePath, "temporary");
            string escapedPath = filePath.Replace("'", "''", StringComparison.Ordinal);
            PowerShellToolExecutor executor = new(
                new PowerShellToolExecutionOptions(
                    BlockAtOrAboveRiskLevel: ToolRiskLevel.Critical,
                    AllowedFileSystemRoots: new[] { root }),
                loggerFactory.CreateLogger<PowerShellToolExecutor>());

            ToolResult result = await executor.ExecuteAsync(
                new ToolCall(
                    "call-allowed-high",
                    PowerShellToolIds.ExecutePowerShell,
                    JsonSerializer.Serialize(new
                    {
                        command = $"Remove-Item -LiteralPath '{escapedPath}'",
                        workingDirectory = root,
                        timeoutSeconds = 5
                    })),
                CreateContext());

            Assert.True(result.Success);
            Assert.False(File.Exists(filePath));
            Assert.Equal("allowed", result.Metadata?["powershellSafetyDecision"]);
            Assert.Equal(ToolRiskLevel.High.ToString(), result.Metadata?["powershellRiskLevel"]);
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public async Task ExecuteAsync_RestrictsFileSystemToolsToAllowedRoots()
    {
        using ILoggerFactory loggerFactory = TestLogging.CreateLoggerFactory();

        string allowedRoot = CreateTempDirectory();
        string deniedRoot = CreateTempDirectory();
        try
        {
            string allowedFile = Path.Combine(allowedRoot, "allowed.txt");
            string deniedFile = Path.Combine(deniedRoot, "denied.txt");
            await File.WriteAllTextAsync(allowedFile, "allowed");
            await File.WriteAllTextAsync(deniedFile, "denied");

            PowerShellToolExecutor executor = new(
                new PowerShellToolExecutionOptions(AllowedFileSystemRoots: new[] { allowedRoot }),
                loggerFactory.CreateLogger<PowerShellToolExecutor>());

            ToolResult allowedRead = await executor.ExecuteAsync(
                new ToolCall(
                    "call-allowed-read",
                    PowerShellToolIds.ReadTextFile,
                    JsonSerializer.Serialize(new { path = allowedFile })),
                CreateContext());

            ToolResult deniedRead = await executor.ExecuteAsync(
                new ToolCall(
                    "call-denied-read",
                    PowerShellToolIds.ReadTextFile,
                    JsonSerializer.Serialize(new { path = deniedFile })),
                CreateContext());

            Assert.True(allowedRead.Success);
            Assert.Equal("allowed", allowedRead.Output);
            Assert.False(deniedRead.Success);
            Assert.Equal(ToolExecutionFailureKind.PermissionDenied, deniedRead.FailureKind);
            Assert.Equal("denied", deniedRead.Metadata?["pathPolicyDecision"]);
            Assert.Equal("path", deniedRead.Metadata?["pathPolicyArgument"]);
        }
        finally
        {
            DeleteTempDirectory(allowedRoot);
            DeleteTempDirectory(deniedRoot);
        }
    }

    [Fact]
    public async Task ExecuteAsync_RestrictsPowerShellWorkingDirectoryToAllowedRoots()
    {
        using ILoggerFactory loggerFactory = TestLogging.CreateLoggerFactory();

        string allowedRoot = CreateTempDirectory();
        string deniedRoot = CreateTempDirectory();
        try
        {
            PowerShellToolExecutor executor = new(
                new PowerShellToolExecutionOptions(AllowedFileSystemRoots: new[] { allowedRoot }),
                loggerFactory.CreateLogger<PowerShellToolExecutor>());

            ToolResult result = await executor.ExecuteAsync(
                new ToolCall(
                    "call-denied-working-directory",
                    PowerShellToolIds.ExecutePowerShell,
                    JsonSerializer.Serialize(new
                    {
                        command = "Write-Output 'should-not-run'",
                        workingDirectory = deniedRoot,
                        timeoutSeconds = 5
                    })),
                CreateContext());

            Assert.False(result.Success);
            Assert.Equal(ToolExecutionFailureKind.PermissionDenied, result.FailureKind);
            Assert.Equal("denied", result.Metadata?["pathPolicyDecision"]);
            Assert.Equal("workingDirectory", result.Metadata?["pathPolicyArgument"]);
            Assert.Null(result.StandardOutput);
        }
        finally
        {
            DeleteTempDirectory(allowedRoot);
            DeleteTempDirectory(deniedRoot);
        }
    }

    [Fact]
    public void PowerShellCommandSafetyClassifier_ClassifiesPackageManagementAsHighRisk()
    {
        PowerShellCommandSafetyClassifier classifier = new();

        PowerShellCommandSafetyAssessment assessment = classifier.Assess("winget install Example.Package");

        Assert.Equal(ToolRiskLevel.High, assessment.RiskLevel);
        Assert.Equal("package-management", assessment.Category);
    }

    private static void AssertInvalidArgument(ToolResult result, string argumentName)
    {
        Assert.False(result.Success);
        Assert.Equal(ToolExecutionFailureKind.InvalidArguments, result.FailureKind);
        Assert.Contains(argumentName, result.Error, StringComparison.Ordinal);
        Assert.Null(result.ExitCode);
        Assert.Null(result.StandardOutput);
        Assert.Null(result.StandardError);
    }

    private static string CreateLongRunningProcessTreeCommand(
        string parentPidPath,
        string childPidPath)
    {
        string escapedParentPidPath = EscapePowerShellLiteral(parentPidPath);
        string escapedChildPidPath = EscapePowerShellLiteral(childPidPath);
        string childScript =
            $"$PID | Set-Content -LiteralPath '{escapedChildPidPath}' -NoNewline; Start-Sleep -Seconds 120";
        string encodedChildScript = Convert.ToBase64String(Encoding.Unicode.GetBytes(childScript));

        return $"$PID | Set-Content -LiteralPath '{escapedParentPidPath}' -NoNewline; " +
               $"& (Join-Path $PSHOME 'powershell.exe') -NoLogo -NoProfile -NonInteractive -EncodedCommand '{encodedChildScript}'";
    }

    private static string EscapePowerShellLiteral(string value)
    {
        return value.Replace("'", "''", StringComparison.Ordinal);
    }

    private static async Task<(Process Parent, Process Child)> WaitForProcessTreeAsync(
        string parentPidPath,
        string childPidPath)
    {
        using CancellationTokenSource timeoutCts = new(ProcessStartupTimeout);

        try
        {
            while (true)
            {
                timeoutCts.Token.ThrowIfCancellationRequested();
                if (TryReadProcessId(parentPidPath, out int parentPid) &&
                    TryReadProcessId(childPidPath, out int childPid))
                {
                    Process? parent = null;
                    Process? child = null;
                    try
                    {
                        parent = Process.GetProcessById(parentPid);
                        child = Process.GetProcessById(childPid);
                        if (!parent.HasExited && !child.HasExited)
                        {
                            return (parent, child);
                        }
                    }
                    catch (ArgumentException)
                    {
                    }
                    catch (InvalidOperationException)
                    {
                    }

                    parent?.Dispose();
                    child?.Dispose();
                }

                await Task.Delay(TimeSpan.FromMilliseconds(25), timeoutCts.Token);
            }
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"PowerShell process tree did not publish live parent and child PIDs within {ProcessStartupTimeout}.");
        }
    }

    private static bool TryReadProcessId(string path, out int processId)
    {
        processId = 0;
        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            return int.TryParse(File.ReadAllText(path), out processId) && processId > 0;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static async Task CleanupProcessAsync(Process? process, string pidPath)
    {
        if (process is null && TryReadProcessId(pidPath, out int processId))
        {
            try
            {
                process = Process.GetProcessById(processId);
            }
            catch (ArgumentException)
            {
                return;
            }
        }

        if (process is null)
        {
            return;
        }

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            await process.WaitForExitAsync().WaitAsync(ProcessExitTimeout);
        }
        catch (Exception)
        {
        }
        finally
        {
            process.Dispose();
        }
    }

    private static ToolExecutionContext CreateContext()
    {
        AgentProfile agent = new(
            "agent-tool-test",
            "Tool Test",
            "Test agent.",
            new AgentExecutionPolicy());

        SessionDescriptor session = new("session-tool-test", agent.AgentId, DateTimeOffset.UtcNow);
        ConversationThread thread = new(
            "thread-tool-test",
            session.SessionId,
            agent.AgentId,
            ConversationThreadStatus.Active,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow);

        return new ToolExecutionContext(session, thread, agent);
    }

    private static string CreateTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "agentkernel-next-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteTempDirectory(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }
}

public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = "Requires Windows PowerShell.";
        }
    }
}
