namespace MacBookLockAgent;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        // One agent per user session. "Local\" scopes the mutex to the session, so fast user
        // switching can run one agent per logged-on user (§12).
        using var single = new Mutex(initiallyOwned: true, @"Local\MacBookLockAgent", out var created);
        if (!created)
        {
            return;
        }
        ApplicationConfiguration.Initialize();
        using var context = new AgentContext();
        Application.Run(context);
    }
}
