# AgentKernel.Next v0.1.0-rc.1 · Draft

A .NET Agent Runtime with tool execution, human approval, persistent state and resumable workflows.

Source review candidate for Windows x64 and .NET 10. Feature frozen with limited maintenance. No NuGet package or compiled distribution. Public license and release approval pending.

- Start with the [offline tutorial](examples/AgentKernel.QuickStart/README.md), with no model service or API key. Try the manual decision path and compare the persisted approval IDs across processes.
- Reference Core and SQLite in a [small console app](eng/consumer/Program.cs). Follow the [integration guide](README.en.md) for providers and authority boundaries.
- The project now requires a stable .NET 10 SDK. The solution and consumer template no longer offer an older framework path. Keep backups and check storage compatibility before reusing any data.
- The Windows workflow uses isolated caches for the five lessons and the full solution. Check its report for the exact commit before approving distribution. SQLitePCLRaw 2.1.14 supplies SQLite 3.54.0 on Windows x64. No live provider test. Advanced recovery remains experimental. Review [support](docs/support.md), [dependencies](THIRD-PARTY.md) and [security](SECURITY.md).

Suggested topics · `dotnet`, `csharp`, `ai-agents`, `tool-calling`, `human-in-the-loop`, `sqlite`, `workflow`
