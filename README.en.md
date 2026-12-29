# AgentKernel.Next

[![Windows .NET 10](https://github.com/strNull/AgentKernel.Next/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/strNull/AgentKernel.Next/actions/workflows/ci.yml)

**A .NET Agent Runtime with tool execution, human approval, persistent state and resumable workflows.** [中文](README.md) · [Lessons](examples/AgentKernel.QuickStart/README.md) · [Architecture and API](docs/guide.md)

We've used AgentKernel.Next with live LLMs in a Windows application.

Suppose a model asks to write a note. The user can decline, request another write, close the app and decide later. The host controls identity, resource access and the decision. The runtime persists the conversation and pending call, checks policy on resume and returns the result or rejection to the model.

**v0.1.0-rc.1 · First public source preview** · [MIT](LICENSE) · By [大司农](https://github.com/strNull)

## Core features

- Stream a reply and continue a conversation on the same thread.
- Register tools, check policy and feed individual results back into the next model turn.
- Persist pending calls and checkpoints in SQLite. Reopen the store in a new process and recheck authority before acting on a decision.

## Five-minute walkthrough

Use a writable copy of the whole repository, a stable .NET 10 x64 SDK and access to NuGet.org for the first restore. Run from the repository root. No API key is needed. One Windows x64 run took about 18 seconds for a cold restore, build and all five lessons, excluding SDK installation. Timing depends on the machine and network.

Check `dotnet --list-sdks` and `dotnet --version` in this directory for a selected 10.0.x SDK. See [SDK troubleshooting](docs/support.md). The optional temporary download script runs the entire verification suite.

~~~powershell
dotnet restore examples/AgentKernel.QuickStart -m:1 --configfile NuGet.Config --no-http-cache -p:NuGetAudit=true -p:NuGetAuditMode=all -p:NuGetAuditLevel=low
dotnet run --project examples/AgentKernel.QuickStart -c Release --no-restore -p:BuildInParallel=false
~~~

1. Expect a streamed follow-up on the same thread. Read two local fixtures and verify the total of 1255 + 2730 = 3985 cents.
2. Expect zero writes after rejection and one after a new approved request. The last lesson pauses and resumes a single approval in separate child processes. Model and human choices are scripted by default. The tools, files and SQLite operations are real.
3. For manual decisions run `dotnet run --project examples/AgentKernel.QuickStart -c Release --no-build -- pause`. Repeat with `resume reject`, then `pause` and `resume approve` in place of the last argument. Check approval IDs, PIDs and the note in `.quickstart` under the build output.

## Integrate with an application

The [console program](eng/consumer/Program.cs) uses a local IModelClient to return Pong with tools disabled. The [template](eng/consumer/Consumer.csproj.in) expects a sibling directory named `AgentKernel.Next`. Rename the source directory if the archive adds a suffix. Start without an existing sibling Consumer folder. Run one command at a time and stop on errors.

~~~powershell
New-Item -ItemType Directory -Path ../Consumer -ErrorAction Stop
Copy-Item ./eng/consumer/Program.cs ../Consumer/
Copy-Item ./eng/consumer/Consumer.csproj.in ../Consumer/Consumer.csproj
dotnet restore ../Consumer/Consumer.csproj --configfile NuGet.Config
dotnet run --project ../Consumer -c Release --no-restore
~~~

## Runtime architecture

~~~mermaid
flowchart TD
    A["Host · AgentProfile"] --> B["AgentKernel"]
    B --> C["DefaultAgentWorkflowRuntime"]
    C --> D["Context + IModelClient"]
    D -->|Tool call| E{"Policy"}
    E -->|Allow| F["IToolExecutor"]
    E -->|Ask| G["SQLite · Checkpoint"]
    G -->|Host resumes| E
    E -->|Reject| H["Tool result"]
    F --> H
    H --> D
    D -->|Final message| A
~~~

See the [complete live C# example](README.md) for the project references and client setup. Only `hello --live` and `tool --live` enable a provider in QuickStart. Use a trusted full HTTPS Chat Completions URL in AGENTKERNEL_MODEL_ENDPOINT, a supported AGENTKERNEL_MODEL_NAME and securely inject AGENTKERNEL_MODEL_API_KEY. Check disclosure and budget first. Calls may incur charges and the tool example sends fixture data. The standalone live snippet sends a request on startup.

Retain the thread ID for follow-ups. Streaming is a preview. Match the catalog and executor IDs. An empty allowlist leaves tools unrestricted. To disable tools, set AllowToolCalls to false and provide an empty router. Check PendingApproval and use TryResumeApprovalAsync with the original identity. Check call IDs, individual results and the target before retrying a write. Completion alone does not guarantee success.

## Build and test

~~~powershell
dotnet restore AgentKernel.Next.sln -m:1 --configfile NuGet.Config
dotnet build AgentKernel.Next.sln -c Release --no-restore -m:1
dotnet test tests/AgentKernel.Next.Core.Tests -c Release --no-build
~~~

For the full acceptance run, use an isolated Windows x64 environment with Git, PowerShell 7.2+, .NET 10 SDK and the matching ASP.NET Core runtime. Append `-DownloadSdk` for a checksum-verified Microsoft SDK in a temporary directory. The command produces private logs in the reported evidence directory.

~~~powershell
pwsh -NoProfile -File ./eng/Verify-Release.ps1
~~~

The Windows x64 checks used SDK 10.0.405 and runtime 10.0.16. Both clean restores and all five lessons passed. The Release suite passed 2,863 tests and the Debug core suite passed 384, with no skips. The separate consumer returned Pong.

## Limits and maintenance

The release checks used simulated models on Windows x64 only. Hosted jobs, complex recovery and memory policies are experimental. The host must enforce isolation and reconcile external effects. Arbitrary exactly-once execution is unsupported.

Features are frozen. Maintenance is limited to fixes for usability, correctness and security boundaries. This preview ships as source only, without NuGet packages or binaries.

Copyright (c) 2026 大司农. Third-party components retain their own licenses.

[Scope](docs/support.md) · [Release notes](RELEASE-NOTES.md) · [Changelog](CHANGELOG.md) · [Security](SECURITY.md) · [Contributing](CONTRIBUTING.md) · [Dependencies](THIRD-PARTY.md) · [MIT License](LICENSE)
