namespace AgentKernel.Next.Core.Tests;

public sealed class ArchitectureBoundaryTests
{
    [Fact]
    public void KernelProjects_DoNotReferencePowerShellToolPack()
    {
        string root = FindRepositoryRoot();
        string sourceRoot = Path.Combine(root, "src");
        HashSet<string> excludedProjects = new(StringComparer.OrdinalIgnoreCase)
        {
            "AgentKernel.Next.Host.Console",
            "AgentKernel.Next.Tools.PowerShell"
        };

        string[] offenders = Directory
            .EnumerateFiles(sourceRoot, "*.csproj", SearchOption.AllDirectories)
            .Where(path => !excludedProjects.Contains(new FileInfo(path).Directory!.Name))
            .Where(ProjectReferencesPowerShellToolPack)
            .Select(path => Path.GetRelativePath(root, path))
            .ToArray();

        Assert.Empty(offenders);
    }

    [Fact]
    public void PowerShellToolPack_DependsOnlyOnAbstractions()
    {
        string root = FindRepositoryRoot();
        string projectPath = Path.Combine(
            root,
            "src",
            "AgentKernel.Next.Tools.PowerShell",
            "AgentKernel.Next.Tools.PowerShell.csproj");

        string[] projectReferences = File
            .ReadAllLines(projectPath)
            .Where(line => line.Contains("<ProjectReference", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        string reference = Assert.Single(projectReferences);
        Assert.Contains("AgentKernel.Next.Abstractions", reference, StringComparison.OrdinalIgnoreCase);
    }

    private static bool ProjectReferencesPowerShellToolPack(string projectPath)
    {
        return File
            .ReadAllText(projectPath)
            .Contains("AgentKernel.Next.Tools.PowerShell", StringComparison.OrdinalIgnoreCase);
    }

    private static string FindRepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "AgentKernel.Next.sln")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Could not find AgentKernel.Next repository root.");
    }
}
