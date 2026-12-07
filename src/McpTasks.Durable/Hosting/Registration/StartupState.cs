namespace McpTasks.Durable.Hosting.Registration;

/// <summary>Whether this process has passed the startup check. Never turns false again.</summary>
/// <remarks>HST-022, HST-024</remarks>
internal sealed class StartupState
{
    private volatile bool _checksPassed;

    public bool ChecksPassed => _checksPassed;

    public void MarkChecksPassed() => _checksPassed = true;
}
