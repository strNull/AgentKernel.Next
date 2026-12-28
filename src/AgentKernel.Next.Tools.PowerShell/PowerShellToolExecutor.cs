using System.Diagnostics;
using System.Text;
using System.Text.Json;
using AgentKernel.Next.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentKernel.Next.Tools.PowerShell;

public sealed class PowerShellToolExecutor : IToolExecutor
{
    private readonly IPowerShellCommandSafetyClassifier _commandSafetyClassifier;
    private readonly ILogger<PowerShellToolExecutor> _logger;
    private readonly PowerShellToolExecutionOptions _options;

    public PowerShellToolExecutor(ILogger<PowerShellToolExecutor>? logger = null)
        : this(PowerShellToolExecutionOptions.Default, new PowerShellCommandSafetyClassifier(), logger)
    {
    }

    public PowerShellToolExecutor(
        PowerShellToolExecutionOptions options,
        ILogger<PowerShellToolExecutor>? logger = null)
        : this(options, new PowerShellCommandSafetyClassifier(), logger)
    {
    }

    public PowerShellToolExecutor(
        PowerShellToolExecutionOptions options,
        IPowerShellCommandSafetyClassifier commandSafetyClassifier,
        ILogger<PowerShellToolExecutor>? logger = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _commandSafetyClassifier = commandSafetyClassifier ?? throw new ArgumentNullException(nameof(commandSafetyClassifier));
        _logger = logger ?? NullLogger<PowerShellToolExecutor>.Instance;
    }

    public async Task<ToolResult> ExecuteAsync(
        ToolCall toolCall,
        ToolExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        try
        {
            _logger.LogInformation(
                "Tool execution started. ToolId={ToolId}, CallId={CallId}, AgentId={AgentId}, SessionId={SessionId}, ThreadId={ThreadId}",
                toolCall.ToolId,
                toolCall.CallId,
                context.Agent.AgentId,
                context.Session.SessionId,
                context.Thread.ThreadId);

            using JsonDocument arguments = ParseArguments(toolCall.ArgumentsJson);
            JsonElement root = arguments.RootElement;

            ToolResult result = toolCall.ToolId switch
            {
                PowerShellToolIds.ExecutePowerShell => await ExecutePowerShellAsync(toolCall, root, cancellationToken),
                PowerShellToolIds.ListFileSystem => ExecuteList(toolCall, root),
                PowerShellToolIds.ReadTextFile => await ExecuteReadTextAsync(toolCall, root, cancellationToken),
                PowerShellToolIds.WriteTextFile => await ExecuteWriteTextAsync(toolCall, root, cancellationToken),
                PowerShellToolIds.DeleteFileSystemItem => ExecuteDelete(toolCall, root),
                PowerShellToolIds.StartProcess => ExecuteStartProcess(toolCall, root),
                _ => CreateResult(
                    toolCall,
                    false,
                    string.Empty,
                    $"Unsupported tool '{toolCall.ToolId}'.",
                    failureKind: ToolExecutionFailureKind.Unsupported)
            };

            _logger.LogInformation(
                "Tool execution completed. ToolId={ToolId}, CallId={CallId}, Success={Success}",
                result.ToolId,
                result.CallId,
                result.Success);

            return result;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.LogWarning(
                ex,
                "Tool execution failed. ToolId={ToolId}, CallId={CallId}",
                toolCall.ToolId,
                toolCall.CallId);

            return CreateResult(
                toolCall,
                false,
                string.Empty,
                ex.Message,
                failureKind: ex is InvalidOperationException
                    ? ToolExecutionFailureKind.InvalidArguments
                    : ToolExecutionFailureKind.Exception);
        }
    }

    private async Task<ToolResult> ExecutePowerShellAsync(
        ToolCall toolCall,
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        string command = GetRequiredString(arguments, "command");
        string? workingDirectory = GetOptionalString(arguments, "workingDirectory");
        int timeoutSeconds = GetOptionalInt(arguments, "timeoutSeconds")
            ?? PowerShellExecutionLimits.DefaultTimeoutSeconds;
        int maxOutputChars = GetOptionalInt(arguments, "maxOutputChars")
            ?? PowerShellExecutionLimits.DefaultMaxOutputChars;

        ValidatePowerShellArguments(command, timeoutSeconds, maxOutputChars);

        DateTimeOffset startedAtUtc = DateTimeOffset.UtcNow;
        PowerShellCommandSafetyAssessment safety = _commandSafetyClassifier.Assess(command);

        if (_options.ShouldBlock(safety.RiskLevel))
        {
            _logger.LogWarning(
                "PowerShell command blocked by safety classifier. CallId={CallId}, RiskLevel={RiskLevel}, Category={Category}, Reason={Reason}, CommandPreview={CommandPreview}",
                toolCall.CallId,
                safety.RiskLevel,
                safety.Category,
                safety.Reason,
                Truncate(command, 160));

            return CreateResult(
                toolCall,
                false,
                string.Empty,
                $"PowerShell command blocked by safety policy: {safety.Reason}",
                startedAtUtc,
                DateTimeOffset.UtcNow,
                failureKind: ToolExecutionFailureKind.PermissionDenied,
                metadata: CreateSafetyMetadata(safety, "blocked"));
        }

        _logger.LogDebug(
            "PowerShell command prepared. CallId={CallId}, TimeoutSeconds={TimeoutSeconds}, WorkingDirectory={WorkingDirectory}, RiskLevel={RiskLevel}, CommandPreview={CommandPreview}",
            toolCall.CallId,
            timeoutSeconds,
            workingDirectory,
            safety.RiskLevel,
            Truncate(command, 160));

        cancellationToken.ThrowIfCancellationRequested();

        using CancellationTokenSource timeoutCts = new();
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        using CancellationTokenSource executionCts = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            timeoutCts.Token);

        ProcessStartInfo startInfo = new()
        {
            FileName = "powershell.exe",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        startInfo.ArgumentList.Add("-NoLogo");
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-ExecutionPolicy");
        startInfo.ArgumentList.Add("Bypass");
        startInfo.ArgumentList.Add("-Command");
        startInfo.ArgumentList.Add(command);

        if (!string.IsNullOrWhiteSpace(workingDirectory))
        {
            string expandedWorkingDirectory = ExpandPath(workingDirectory);
            if (!TryAuthorizePath(toolCall, expandedWorkingDirectory, "workingDirectory", out ToolResult? denied))
            {
                return denied;
            }

            startInfo.WorkingDirectory = expandedWorkingDirectory;
        }

        using Process process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start PowerShell process.");

        using CancellationTokenRegistration terminationRegistration = cancellationToken.Register(
            () => TryKillProcessTree(process));
        Task<BoundedTextCapture> stdoutTask = CaptureBoundedAsync(
            process.StandardOutput,
            PowerShellExecutionLimits.MaximumOutputChars);
        Task<BoundedTextCapture> stderrTask = CaptureBoundedAsync(
            process.StandardError,
            PowerShellExecutionLimits.MaximumOutputChars);

        bool processSettled = true;
        bool timedOut = false;
        try
        {
            await process.WaitForExitAsync(executionCts.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            processSettled = await TryTerminateAndWaitAsync(process);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
        {
            timedOut = !HasProcessExited(process);
            processSettled = await TryTerminateAndWaitAsync(process);
        }

        BoundedTextCapture stdoutCapture;
        BoundedTextCapture stderrCapture;
        if (processSettled)
        {
            try
            {
                BoundedTextCapture[] captures = await Task.WhenAll(stdoutTask, stderrTask);
                stdoutCapture = captures[0];
                stderrCapture = captures[1];
            }
            catch (Exception ex) when (cancellationToken.IsCancellationRequested || timedOut)
            {
                _logger.LogWarning(ex, "PowerShell output cleanup failed after cancellation. CallId={CallId}", toolCall.CallId);
                stdoutCapture = BoundedTextCapture.EmptyTruncated;
                stderrCapture = BoundedTextCapture.EmptyTruncated;
            }
        }
        else
        {
            ObserveCaptureTasks(stdoutTask, stderrTask);
            stdoutCapture = BoundedTextCapture.EmptyTruncated;
            stderrCapture = BoundedTextCapture.EmptyTruncated;
        }

        cancellationToken.ThrowIfCancellationRequested();

        string stdout = stdoutCapture.Text;
        string stderr = stderrCapture.Text;
        bool captureTruncated = stdoutCapture.Truncated || stderrCapture.Truncated;

        if (timedOut)
        {
            string timeoutOutput = string.IsNullOrWhiteSpace(stdout) ? stderr : stdout;
            string truncatedTimeoutOutput = Truncate(timeoutOutput.Trim(), maxOutputChars, out bool timeoutOutputTruncated);
            return CreateResult(
                toolCall,
                false,
                truncatedTimeoutOutput,
                $"PowerShell command timed out after {timeoutSeconds} seconds.",
                startedAtUtc,
                DateTimeOffset.UtcNow,
                null,
                stdout,
                stderr,
                timeoutOutputTruncated || captureTruncated,
                ToolExecutionFailureKind.Timeout,
                MergeSafetyMetadata(
                    new Dictionary<string, string>
                    {
                        ["timeoutSeconds"] = timeoutSeconds.ToString(),
                        ["timedOut"] = "true"
                    },
                    safety,
                    "allowed"));
        }

        bool success = process.ExitCode == 0;
        string output = string.IsNullOrWhiteSpace(stdout) ? stderr : stdout;
        string truncatedOutput = Truncate(output.Trim(), maxOutputChars, out bool outputTruncated);
        _logger.LogInformation(
            "PowerShell process exited. CallId={CallId}, ExitCode={ExitCode}, Success={Success}, OutputLength={OutputLength}, ErrorLength={ErrorLength}",
            toolCall.CallId,
            process.ExitCode,
            success,
            stdout.Length,
            stderr.Length);

        return new ToolResult(
            toolCall.CallId,
            toolCall.ToolId,
            success,
            truncatedOutput,
            success ? null : stderr.Trim(),
            MergeSafetyMetadata(
                new Dictionary<string, string> { ["exitCode"] = process.ExitCode.ToString() },
                safety,
                "allowed"),
            startedAtUtc,
            DateTimeOffset.UtcNow,
            process.ExitCode,
            stdout,
            stderr,
            outputTruncated || captureTruncated,
            success ? ToolExecutionFailureKind.None : ToolExecutionFailureKind.ProcessFailed);
    }

    private ToolResult ExecuteList(ToolCall toolCall, JsonElement arguments)
    {
        string path = ExpandPath(GetRequiredString(arguments, "path"));
        if (!TryAuthorizePath(toolCall, path, "path", out ToolResult? denied))
        {
            return denied;
        }

        _logger.LogDebug("Listing file system path. CallId={CallId}, Path={Path}", toolCall.CallId, path);
        if (!Directory.Exists(path))
        {
            return CreateResult(
                toolCall,
                false,
                string.Empty,
                $"Directory '{path}' was not found.",
                failureKind: ToolExecutionFailureKind.NotFound);
        }

        DirectoryInfo directory = new(path);
        StringBuilder builder = new();
        builder.AppendLine($"Directory: {directory.FullName}");
        builder.AppendLine();

        foreach (FileSystemInfo item in directory.EnumerateFileSystemInfos().OrderBy(item => item.Name))
        {
            string kind = item is DirectoryInfo ? "dir " : "file";
            builder.AppendLine($"{kind} {item.LastWriteTime:yyyy-MM-dd HH:mm:ss} {item.Name}");
        }

        string output = Truncate(
            builder.ToString().TrimEnd(),
            PowerShellExecutionLimits.DefaultMaxOutputChars,
            out bool outputTruncated);
        return CreateResult(toolCall, true, output, outputTruncated: outputTruncated);
    }

    private async Task<ToolResult> ExecuteReadTextAsync(
        ToolCall toolCall,
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        string path = ExpandPath(GetRequiredString(arguments, "path"));
        int maxChars = GetOptionalInt(arguments, "maxChars") ?? 12_000;
        if (!TryAuthorizePath(toolCall, path, "path", out ToolResult? denied))
        {
            return denied;
        }

        _logger.LogDebug("Reading text file. CallId={CallId}, Path={Path}, MaxChars={MaxChars}", toolCall.CallId, path, maxChars);

        if (!File.Exists(path))
        {
            return CreateResult(
                toolCall,
                false,
                string.Empty,
                $"File '{path}' was not found.",
                failureKind: ToolExecutionFailureKind.NotFound);
        }

        string content = await File.ReadAllTextAsync(path, Encoding.UTF8, cancellationToken);
        bool outputTruncated = false;
        if (content.Length > maxChars)
        {
            content = content[..maxChars] + $"{Environment.NewLine}[truncated]";
            outputTruncated = true;
        }

        return CreateResult(toolCall, true, content, outputTruncated: outputTruncated);
    }

    private async Task<ToolResult> ExecuteWriteTextAsync(
        ToolCall toolCall,
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        string path = ExpandPath(GetRequiredString(arguments, "path"));
        string content = GetRequiredString(arguments, "content");
        bool overwrite = GetOptionalBool(arguments, "overwrite") ?? false;
        if (!TryAuthorizePath(toolCall, path, "path", out ToolResult? denied))
        {
            return denied;
        }

        _logger.LogDebug("Writing text file. CallId={CallId}, Path={Path}, Overwrite={Overwrite}, ContentLength={ContentLength}", toolCall.CallId, path, overwrite, content.Length);

        if (File.Exists(path) && !overwrite)
        {
            return CreateResult(
                toolCall,
                false,
                string.Empty,
                $"File '{path}' already exists.",
                failureKind: ToolExecutionFailureKind.PermissionDenied);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, content, Encoding.UTF8, cancellationToken);
        return CreateResult(
            toolCall,
            true,
            $"Wrote text file: {path}",
            artifacts: new[]
            {
                new ToolExecutionArtifact(
                    Guid.NewGuid().ToString("N"),
                    "file",
                    path,
                    Path.GetFileName(path),
                    "text/plain",
                    Encoding.UTF8.GetByteCount(content))
            });
    }

    private ToolResult ExecuteDelete(ToolCall toolCall, JsonElement arguments)
    {
        string path = ExpandPath(GetRequiredString(arguments, "path"));
        bool recursive = GetOptionalBool(arguments, "recursive") ?? false;
        if (!TryAuthorizePath(toolCall, path, "path", out ToolResult? denied))
        {
            return denied;
        }

        _logger.LogWarning("Deleting file system item. CallId={CallId}, Path={Path}, Recursive={Recursive}", toolCall.CallId, path, recursive);

        if (File.Exists(path))
        {
            File.Delete(path);
            return CreateResult(toolCall, true, $"Deleted file: {path}");
        }

        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive);
            return CreateResult(toolCall, true, $"Deleted directory: {path}");
        }

        return CreateResult(
            toolCall,
            false,
            string.Empty,
            $"Path '{path}' was not found.",
            failureKind: ToolExecutionFailureKind.NotFound);
    }

    private ToolResult ExecuteStartProcess(ToolCall toolCall, JsonElement arguments)
    {
        string fileName = GetRequiredString(arguments, "fileName");
        string? processArguments = GetOptionalString(arguments, "arguments");
        string? workingDirectory = GetOptionalString(arguments, "workingDirectory");
        _logger.LogInformation("Starting process. CallId={CallId}, FileName={FileName}, WorkingDirectory={WorkingDirectory}", toolCall.CallId, fileName, workingDirectory);

        ProcessStartInfo startInfo = new()
        {
            FileName = fileName,
            Arguments = processArguments ?? string.Empty,
            UseShellExecute = true
        };

        if (!string.IsNullOrWhiteSpace(workingDirectory))
        {
            string expandedWorkingDirectory = ExpandPath(workingDirectory);
            if (!TryAuthorizePath(toolCall, expandedWorkingDirectory, "workingDirectory", out ToolResult? denied))
            {
                return denied;
            }

            startInfo.WorkingDirectory = expandedWorkingDirectory;
        }

        Process process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Failed to start process '{fileName}'.");

        return CreateResult(
            toolCall,
            true,
            $"Started process '{fileName}'.",
            metadata: new Dictionary<string, string> { ["processId"] = process.Id.ToString() });
    }

    private static string Truncate(string value, int maxLength)
    {
        if (value.Length <= maxLength)
        {
            return value;
        }

        return value[..maxLength] + "...";
    }

    private static string Truncate(string value, int maxLength, out bool truncated)
    {
        truncated = value.Length > maxLength;
        return truncated
            ? value[..maxLength] + $"{Environment.NewLine}[truncated]"
            : value;
    }

    private static ToolResult CreateResult(
        ToolCall toolCall,
        bool success,
        string output,
        string? error = null,
        DateTimeOffset? startedAtUtc = null,
        DateTimeOffset? completedAtUtc = null,
        int? exitCode = null,
        string? standardOutput = null,
        string? standardError = null,
        bool outputTruncated = false,
        ToolExecutionFailureKind failureKind = ToolExecutionFailureKind.None,
        IReadOnlyDictionary<string, string>? metadata = null,
        IReadOnlyList<ToolExecutionArtifact>? artifacts = null)
    {
        DateTimeOffset started = startedAtUtc ?? DateTimeOffset.UtcNow;
        return new ToolResult(
            toolCall.CallId,
            toolCall.ToolId,
            success,
            output,
            error,
            metadata,
            started,
            completedAtUtc ?? DateTimeOffset.UtcNow,
            exitCode,
            standardOutput,
            standardError,
            outputTruncated,
            success ? ToolExecutionFailureKind.None : failureKind,
            artifacts);
    }

    private static void ValidatePowerShellArguments(
        string command,
        int timeoutSeconds,
        int maxOutputChars)
    {
        if (command.Length > PowerShellExecutionLimits.MaximumCommandLength)
        {
            throw new InvalidOperationException(
                $"Argument 'command' must not exceed {PowerShellExecutionLimits.MaximumCommandLength} characters.");
        }

        if (timeoutSeconds is < PowerShellExecutionLimits.MinimumTimeoutSeconds or > PowerShellExecutionLimits.MaximumTimeoutSeconds)
        {
            throw new InvalidOperationException(
                $"Argument 'timeoutSeconds' must be between {PowerShellExecutionLimits.MinimumTimeoutSeconds} " +
                $"and {PowerShellExecutionLimits.MaximumTimeoutSeconds}.");
        }

        if (maxOutputChars is < PowerShellExecutionLimits.MinimumOutputChars or > PowerShellExecutionLimits.MaximumOutputChars)
        {
            throw new InvalidOperationException(
                $"Argument 'maxOutputChars' must be between {PowerShellExecutionLimits.MinimumOutputChars} " +
                $"and {PowerShellExecutionLimits.MaximumOutputChars}.");
        }
    }

    private async Task<bool> TryTerminateAndWaitAsync(Process process)
    {
        if (!TryKillProcessTree(process))
        {
            return false;
        }

        try
        {
            await process.WaitForExitAsync(CancellationToken.None);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to settle PowerShell process after termination was requested.");
            return false;
        }
    }

    private bool HasProcessExited(Process process)
    {
        try
        {
            return process.HasExited;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to inspect PowerShell process state during timeout cleanup.");
            return false;
        }
    }

    private bool TryKillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            return true;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to terminate PowerShell process tree during cancellation cleanup.");
            return false;
        }
    }

    private static async Task<BoundedTextCapture> CaptureBoundedAsync(
        StreamReader reader,
        int maximumChars)
    {
        char[] buffer = new char[4096];
        StringBuilder builder = new(Math.Min(buffer.Length, maximumChars));
        bool truncated = false;
        int charsRead;

        while ((charsRead = await reader.ReadAsync(buffer.AsMemory())) > 0)
        {
            int remaining = maximumChars - builder.Length;
            if (remaining > 0)
            {
                builder.Append(buffer, 0, Math.Min(charsRead, remaining));
            }

            if (charsRead > remaining)
            {
                truncated = true;
            }
        }

        return new BoundedTextCapture(builder.ToString(), truncated);
    }

    private static void ObserveCaptureTasks(params Task<BoundedTextCapture>[] captureTasks)
    {
        foreach (Task<BoundedTextCapture> captureTask in captureTasks)
        {
            _ = captureTask.ContinueWith(
                static task => _ = task.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private sealed record BoundedTextCapture(string Text, bool Truncated)
    {
        public static BoundedTextCapture EmptyTruncated { get; } = new(string.Empty, true);
    }

    private static Dictionary<string, string> CreateSafetyMetadata(
        PowerShellCommandSafetyAssessment safety,
        string decision)
    {
        Dictionary<string, string> metadata = new(StringComparer.OrdinalIgnoreCase)
        {
            ["powershellSafetyDecision"] = decision,
            ["powershellRiskLevel"] = safety.RiskLevel.ToString(),
            ["powershellRiskReason"] = safety.Reason
        };

        if (!string.IsNullOrWhiteSpace(safety.Category))
        {
            metadata["powershellRiskCategory"] = safety.Category;
        }

        if (!string.IsNullOrWhiteSpace(safety.MatchedPattern))
        {
            metadata["powershellMatchedPattern"] = Truncate(safety.MatchedPattern, 160);
        }

        return metadata;
    }

    private static Dictionary<string, string> MergeSafetyMetadata(
        Dictionary<string, string> metadata,
        PowerShellCommandSafetyAssessment safety,
        string decision)
    {
        foreach (KeyValuePair<string, string> pair in CreateSafetyMetadata(safety, decision))
        {
            metadata[pair.Key] = pair.Value;
        }

        return metadata;
    }

    private bool TryAuthorizePath(
        ToolCall toolCall,
        string path,
        string argumentName,
        out ToolResult denial)
    {
        denial = null!;
        if (_options.AllowedFileSystemRoots is null || _options.AllowedFileSystemRoots.Count == 0)
        {
            return true;
        }

        string fullPath = Path.GetFullPath(path);
        foreach (string root in _options.AllowedFileSystemRoots)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                continue;
            }

            string allowedRoot = Path.GetFullPath(ExpandPath(root));
            if (IsPathInsideRoot(fullPath, allowedRoot))
            {
                return true;
            }
        }

        _logger.LogWarning(
            "PowerShell file system path blocked by allowed roots. ToolId={ToolId}, CallId={CallId}, Argument={Argument}, Path={Path}",
            toolCall.ToolId,
            toolCall.CallId,
            argumentName,
            fullPath);

        denial = CreateResult(
            toolCall,
            false,
            string.Empty,
            $"Path access denied by PowerShell tool policy: argument '{argumentName}' is outside allowed roots.",
            failureKind: ToolExecutionFailureKind.PermissionDenied,
            metadata: new Dictionary<string, string>
            {
                ["pathPolicyDecision"] = "denied",
                ["pathPolicyArgument"] = argumentName,
                ["pathPolicyPath"] = fullPath
            });
        return false;
    }

    private static bool IsPathInsideRoot(string path, string root)
    {
        string normalizedPath = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string normalizedRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        return normalizedPath.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase) ||
               normalizedPath.StartsWith(
                   normalizedRoot + Path.DirectorySeparatorChar,
                   StringComparison.OrdinalIgnoreCase) ||
               normalizedPath.StartsWith(
                   normalizedRoot + Path.AltDirectorySeparatorChar,
                   StringComparison.OrdinalIgnoreCase);
    }

    private static JsonDocument ParseArguments(string argumentsJson)
    {
        string json = string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson;
        return JsonDocument.Parse(json);
    }

    private static string GetRequiredString(JsonElement root, string propertyName)
    {
        string? value = GetOptionalString(root, propertyName);
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException($"Argument '{propertyName}' is required.");
        }

        return value;
    }

    private static string? GetOptionalString(JsonElement root, string propertyName)
    {
        return root.TryGetProperty(propertyName, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static bool? GetOptionalBool(JsonElement root, string propertyName)
    {
        return root.TryGetProperty(propertyName, out JsonElement value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : null;
    }

    private static int? GetOptionalInt(JsonElement root, string propertyName)
    {
        return root.TryGetProperty(propertyName, out JsonElement value) && value.TryGetInt32(out int result)
            ? result
            : null;
    }

    private static string ExpandPath(string path)
    {
        string expanded = Environment.ExpandEnvironmentVariables(path);
        if (expanded == "~")
        {
            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        if (expanded.StartsWith($"~{Path.DirectorySeparatorChar}", StringComparison.Ordinal) ||
            expanded.StartsWith($"~{Path.AltDirectorySeparatorChar}", StringComparison.Ordinal))
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                expanded[2..]);
        }

        return Path.GetFullPath(expanded);
    }
}
