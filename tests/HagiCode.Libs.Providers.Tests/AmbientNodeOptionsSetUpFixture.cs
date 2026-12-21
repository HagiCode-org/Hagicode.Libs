// A [SetUpFixture] without a namespace applies to the whole assembly. The agent CLI launch tests assert the exact NODE_OPTIONS a
// launch produces, and a launched process inherits this process's environment, so a NODE_OPTIONS set on the developer's machine
// or the CI runner (for example --max-old-space-size) would change those results. Clear it for the run and restore it afterwards.
[SetUpFixture]
public sealed class AmbientNodeOptionsSetUpFixture
{
    private const string VariableName = "NODE_OPTIONS";

    private string? _original;

    [OneTimeSetUp]
    public void ClearAmbientNodeOptions()
    {
        _original = Environment.GetEnvironmentVariable(VariableName);
        Environment.SetEnvironmentVariable(VariableName, null);
    }

    [OneTimeTearDown]
    public void RestoreAmbientNodeOptions()
    {
        Environment.SetEnvironmentVariable(VariableName, _original);
    }
}
