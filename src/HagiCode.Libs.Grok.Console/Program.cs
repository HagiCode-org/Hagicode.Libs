using HagiCode.Libs.ConsoleTesting;
using HagiCode.Libs.Providers.Grok;

namespace HagiCode.Libs.Grok.Console;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        var definition = GrokConsoleDefinition.Instance;

        await using var services = ConsoleHost.BuildServiceProvider();
        var provider = ConsoleHost.GetProvider<GrokOptions>(services);
        var formatter = new ProviderConsoleOutputFormatter();
        var runner = new GrokConsoleRunner(definition, provider, formatter);

        return await ProviderConsoleCommandDispatcher.DispatchAsync(args, definition, runner);
    }
}
