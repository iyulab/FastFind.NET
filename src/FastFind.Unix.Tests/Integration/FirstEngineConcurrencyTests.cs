using System.Reflection;
using System.Runtime.Loader;
using AwesomeAssertions;

namespace FastFind.Unix.Tests.Integration;

/// <summary>
/// The platform assembly is loaded, and its factory registered, by the first call that needs it. These tests run
/// that first call in an assembly load context of their own, because in the test process itself it happened long ago.
/// </summary>
public class FirstEngineConcurrencyTests
{
    [Fact]
    public async Task ACallThatArrivesWhileThePlatformAssemblyIsLoading_WaitsForItsFactory()
    {
        if (OperatingSystem.IsWindows()) return; // FastFind.Unix registers nothing there

        using var loading = new ManualResetEventSlim();
        using var mayLoad = new ManualResetEventSlim();
        var context = new FreshFastFindContext(() =>
        {
            loading.Set();
            mayLoad.Wait(TimeSpan.FromSeconds(30));
        });
        var create = context.CreateSearchEngineMethod();

        var first = Task.Factory.StartNew(() => create.Invoke(null, [null]), TaskCreationOptions.LongRunning);
        loading.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue("the first call loads the platform assembly");

        var second = Task.Factory.StartNew(() => create.Invoke(null, [null]), TaskCreationOptions.LongRunning);
        var early = await Task.WhenAny(second, Task.Delay(TimeSpan.FromMilliseconds(500)));
        var secondEndedBeforeTheLoad = early == second;
        mayLoad.Set();

        var engines = await Task.WhenAll(first, second);

        secondEndedBeforeTheLoad.Should().BeFalse("no factory was registered yet, so there was nothing to answer with");
        engines.Should().AllSatisfy(engine => engine.Should().NotBeNull());
        foreach (var engine in engines) ((IDisposable)engine!).Dispose();
    }

    /// <summary>Loads its own copies of the library's assemblies; everything else is shared with the test process.</summary>
    private sealed class FreshFastFindContext(Action onPlatformAssemblyLoad) : AssemblyLoadContext("fresh-fastfind")
    {
        public MethodInfo CreateSearchEngineMethod()
        {
            var finder = LoadFromAssemblyPath(PathOf("FastFind")).GetType("FastFind.FastFinder", throwOnError: true)!;
            return finder.GetMethods(BindingFlags.Public | BindingFlags.Static).Single(m =>
                m.Name == "CreateSearchEngine"
                && m.GetParameters() is [{ ParameterType.Name: "ILoggerFactory" }]);
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            if (assemblyName.Name is not ("FastFind" or "FastFind.Unix")) return null;
            if (assemblyName.Name == "FastFind.Unix") onPlatformAssemblyLoad();
            return LoadFromAssemblyPath(PathOf(assemblyName.Name));
        }

        private static string PathOf(string name) => Path.Combine(AppContext.BaseDirectory, name + ".dll");
    }
}
