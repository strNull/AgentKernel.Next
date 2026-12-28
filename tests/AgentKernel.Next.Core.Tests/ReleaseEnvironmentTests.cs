using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Xunit.Abstractions;

namespace AgentKernel.Next.Core.Tests;

public sealed class ReleaseEnvironmentTests(ITestOutputHelper output)
{
    [Fact]
    public void TestHostRunsOnTargetRuntime()
    {
        var entry = Assembly.GetEntryAssembly();
        // The runner's entry assembly can target an older framework than the tests.
        var target = typeof(ReleaseEnvironmentTests).Assembly
            .GetCustomAttribute<TargetFrameworkAttribute>()?.FrameworkName;
        output.WriteLine($"Runtime={RuntimeInformation.FrameworkDescription} Target={target} " +
                         $"Host={entry?.GetName().Name} HostVersion={entry?.GetName().Version} " +
                         $"HostBuild={entry?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion} " +
                         $"HostTarget={AppContext.TargetFrameworkName} xUnit={typeof(FactAttribute).Assembly.GetName().Version}");
        Assert.Equal(".NETCoreApp,Version=v10.0", target);
        Assert.Equal(10, Environment.Version.Major);
    }
}
