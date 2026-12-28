namespace AgentKernel.Next.Core.Tests;

internal static class ProcessProbePath
{
    public static string Resolve(string repository)
    {
        var output = new DirectoryInfo(AppContext.BaseDirectory);
        string configuration = output.Parent?.Name
            ?? throw new InvalidOperationException("Expected a configuration and target framework directory.");
        const string probe = "AgentKernel.Next.BoundaryStore.ProcessProbe";
        string path = Path.Combine(repository, "tests", probe, "bin", configuration, output.Name, probe + ".dll");
        return File.Exists(path) ? path : throw new FileNotFoundException(
            "Build the solution with the same configuration and framework before running process tests.", path);
    }
}
