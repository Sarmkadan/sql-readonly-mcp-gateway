namespace SqlReadonlyMcpGateway.IntegrationTests;

/// <summary>
/// A fact that is skipped, not failed, when the named environment variable is unset or blank.
/// The variable holds a connection string for a disposable test database.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = true)]
public sealed class RequiresDatabaseFactAttribute : FactAttribute
{
    public RequiresDatabaseFactAttribute(string environmentVariable)
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(environmentVariable)))
        {
            Skip = $"Set {environmentVariable} to a connection string for a disposable database to run this test.";
        }
    }
}
