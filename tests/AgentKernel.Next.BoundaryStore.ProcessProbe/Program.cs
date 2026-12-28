using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Infrastructure.FileSystem;

if (args.Length > 3 && args[2] == "managed-input-bind")
{
    IAgentExecutionExternalInputStore inputs = new FileSystemAgentStore(args[0]);
    System.Text.Json.JsonSerializerOptions options = new();
    options.Converters.Add(new ExecutionContinuationPayloadConverter());
    ExecutionContinuationBindRequest request = System.Text.Json.JsonSerializer.Deserialize<ExecutionContinuationBindRequest>(
        await File.ReadAllTextAsync(args[3]), options)!;
    Console.WriteLine("READY");
    if (Console.ReadLine() != "GO") return 2;
    using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
    Console.WriteLine((await inputs.TryBindManagedExternalInputContinuationAsync(request, timeout.Token)).Outcome);
    return 0;
}

if (args.Length > 4 && args[2] == "advice-charge")
{
    IExecutionEvaluationAdviceStore adviceStore = new FileSystemAgentStore(args[0]);
    EvaluationDispatchContext context = System.Text.Json.JsonSerializer.Deserialize<EvaluationDispatchContext>(
        await File.ReadAllTextAsync(args[3]))!;
    ExecutionBudgetStorageReadiness readiness = System.Text.Json.JsonSerializer.Deserialize<ExecutionBudgetStorageReadiness>(
        await File.ReadAllTextAsync(args[4]))!;
    Console.WriteLine("READY");
    if (Console.ReadLine() != "GO") return 2;
    using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(20));
    Console.WriteLine((await adviceStore.TryChargeOnceAsync(context, readiness, timeout.Token)).ToString());
    return 0;
}

if (args.Length > 4 && args[2] == "budget-bind")
{
    IAgentExecutionIterationBudgetStore budgetStore = args.Length > 5 && args[5] == "sqlite"
        ? new AgentKernel.Next.Infrastructure.Sqlite.SqliteAgentStore(Path.Combine(args[0], "store.db"))
        : new FileSystemAgentStore(args[0]);
    string json = await File.ReadAllTextAsync(args[3]);
    System.Text.Json.JsonSerializerOptions budgetProbeOptions = new();
    budgetProbeOptions.Converters.Add(new ExecutionContinuationPayloadConverter());
    ExecutionStartBindRequest? startRequest = args[4] == "start"
        ? System.Text.Json.JsonSerializer.Deserialize<ExecutionStartBindRequest>(json, budgetProbeOptions) : null;
    ExecutionContinuationBindRequest? continuationRequest = args[4] == "continuation"
        ? System.Text.Json.JsonSerializer.Deserialize<ExecutionContinuationBindRequest>(json, budgetProbeOptions) : null;
    if (startRequest is null && continuationRequest is null) return 4;
    Console.WriteLine("READY");
    if (Console.ReadLine() != "GO") return 2;
    using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(20));
    Console.WriteLine(startRequest is not null
        ? (await budgetStore.TryBindStartAsync(startRequest, timeout.Token)).Outcome.ToString()
        : (await budgetStore.TryBindContinuationAsync(continuationRequest!, timeout.Token)).Outcome.ToString());
    return 0;
}

if (args.Length > 2 && args[2] == "decision")
{
    IAgentDecisionStore decisions = new FileSystemAgentDecisionStore(args[0]);
    AgentDecisionRecord record = new(new(new("decision-host", "actor", "conversation", "agent"), "input", 1),
        args[1], "fingerprint", "snapshot-1", 1, AgentDecisionState.Sampling, 0, 2,
        "decision-session", "decision-thread", null, [], null, false, null,
        DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);
    bool validation = args.Length > 3 && args[3] == "validate";
    if (validation) record = record with { DecisionId = "shared-decision", Validation = new(new("rules", "v1"), []) };
    Console.WriteLine("READY");
    if (Console.ReadLine() != "GO") return 2;
    using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(20));
    AgentDecisionStoreResult reservation = await decisions.TryCreateAsync(record, timeout.Token);
    if (validation && reservation.Outcome == AgentDecisionOutcome.Created)
    {
        AgentDecisionRecord charged = record with { Version = 2, InvocationCount = 1, ProtocolStateJson = "[]" };
        if ((await decisions.TryUpdateAsync(charged, 1, timeout.Token)).Outcome != AgentDecisionOutcome.Updated) return 3;
        AgentDecisionCandidate candidate = new([args[1]], [], []);
        AgentDecisionValidationAttempt ready = new(1, AgentDecisionValidationRules.CandidateDigest(candidate),
            AgentDecisionValidationDisposition.Ready, []);
        AgentDecisionRecord handoff = charged with
        {
            Version = 3, State = AgentDecisionState.AwaitingHost, Candidate = candidate, ProtocolClosed = true,
            Validation = charged.Validation! with { Attempts = [ready] }
        };
        if ((await decisions.TryUpdateAsync(handoff, 2, timeout.Token)).Outcome != AgentDecisionOutcome.Updated) return 3;
    }
    Console.WriteLine(reservation.Outcome);
    return 0;
}

IAgentExecutionBoundaryStore store = new FileSystemAgentStore(args[0]);
if (args.Length > 3 && args[2] == "terminalize-tool-writer")
{
    // Do not read the Execution aggregate here: the competing terminalization
    // deliberately owns its lock while this process tests the root writer guard.
    ToolExecutionPreparation preparation = new(args[1], ToolExecutionSourceKind.Direct,
        "boundary-session", "thread", "boundary-agent", args[3], 1, 0,
        "test.no-execution", "cross-process-call", "{}", DateTimeOffset.UtcNow);
    ((FileSystemAgentStore)store).ClosureGuardAcquiring = () => Console.WriteLine("GUARD_ATTEMPT");
    Console.WriteLine("READY");
    if (Console.ReadLine() != "GO") return 2;
    using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
    Task<ToolExecutionPrepareResult> mutation = ((IToolExecutionStateStore)store).TryPrepareAsync(preparation, timeout.Token);
    if (mutation.IsCompleted) return 3;
    Console.WriteLine("WAITING");
    Console.WriteLine((await mutation).Outcome);
    return 0;
}
AgentExecutionSnapshot snapshot = await store.GetAsync(new("boundary-session", "boundary-agent"), "execution")
    ?? throw new InvalidOperationException("Fixture missing.");
if (args.Length > 2 && args[2] == "start")
{
    ExecutionStartBindRequest start = new(args[1], snapshot.Scope, "execution", snapshot.Record.Version,
        "fingerprint", "schema", new("admission-" + args[1], "activation-" + args[1], "run-" + args[1])
        { ActivationPayloadIdentity = "payload" },
        new("run-" + args[1], AgentRunJobKind.Run, AgentProfile.CreateBasic(snapshot.Scope.AgentId, "Agent", "System"),
            new(snapshot.Scope.SessionId, MultimodalMessageFactory.Text(MessageRole.User, "start"), "thread")));
    Console.WriteLine("READY");
    if (Console.ReadLine() != "GO") return 2;
    Console.WriteLine((await ((IAgentExecutionStartStore)store).TryBindStartAsync(start)).Outcome);
    return 0;
}
if (args.Length > 2 && args[2] == "abandon")
{
    AgentExecutionAbandonRequest request = new(snapshot.Scope, "execution", args[1], snapshot.Record.Version, "host.stop");
    Console.WriteLine("READY");
    if (Console.ReadLine() != "GO") return 2;
    Console.WriteLine((await ((IAgentExecutionAbandonStore)store).TryAbandonAsync(request)).Disposition);
    return 0;
}
if (args.Length > 2 && args[2] == "terminalize")
{
    AgentExecutionTerminalizationRequest request = new(snapshot.Scope, "execution", args[1], snapshot.Record.Version,
        snapshot.AcceptedExitReceipt!.ExitReceiptId, new(AgentExecutionTerminalOutcome.Succeeded, snapshot.Record.GoalAnchorRef,
            new("fake-host", "verification", "revision-1", "sha256:" + new string('a', 64)), "host.verified"));
    Console.WriteLine("READY");
    if (Console.ReadLine() != "GO") return 2;
    Console.WriteLine((await ((IAgentExecutionTerminalizationStore)store).TryTerminalizeAsync(request)).Disposition);
    return 0;
}
ExecutionBoundaryFence fence = ExecutionBoundaryRules.CreateFence(snapshot);
if (args.Length > 2 && args[2] == "continuation")
{
    ExecutionContinuationBindRequest request = new(args[1], snapshot.Scope, "execution", snapshot.Record.Version,
        "exit", "fingerprint", "schema", ExecutionContinuationIntent.NormalResume,
        new("admission-" + args[1], "activation-" + args[1], "run-" + args[1]) { ActivationPayloadIdentity = "payload" },
        new("run-" + args[1], AgentRunJobKind.Run, AgentProfile.CreateBasic(snapshot.Scope.AgentId, "Agent", "System")));
    Console.WriteLine("READY");
    if (Console.ReadLine() != "GO") return 2;
    Console.WriteLine((await ((IAgentExecutionContinuationStore)store).TryBindContinuationAsync(request)).Outcome);
    return 0;
}
Console.WriteLine("READY");
if (Console.ReadLine() != "GO") return 2;
ExecutionAdmissionWriteResult result = await store.BeginHandoffAsync(new(fence, args[1]));
Console.WriteLine(result.Outcome);
return 0;
