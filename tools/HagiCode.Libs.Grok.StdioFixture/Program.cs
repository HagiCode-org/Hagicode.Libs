namespace HagiCode.Libs.Grok.StdioFixture;

/// <summary>
/// Entry point. The arguments are recorded when <c>GROK_FIXTURE_ARGV_FILE</c> is set, so a test can check the argv the provider built.
/// <c>GROK_FIXTURE_NO_LOAD_SESSION=1</c> makes the agent advertise no <c>loadSession</c> capability.
/// </summary>
internal static class Program
{
    public static int Main(string[] args)
    {
        var argvFile = Environment.GetEnvironmentVariable("GROK_FIXTURE_ARGV_FILE");
        if (!string.IsNullOrWhiteSpace(argvFile))
        {
            File.WriteAllText(argvFile, string.Join('\n', args));
        }

        var loadSession = Environment.GetEnvironmentVariable("GROK_FIXTURE_NO_LOAD_SESSION") is not "1";
        return new GrokFixtureAgent(loadSession).Run();
    }
}
