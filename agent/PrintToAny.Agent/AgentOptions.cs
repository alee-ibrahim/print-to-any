namespace PrintToAny.Agent;

public sealed class AgentOptions
{
    public const string SectionName = "Agent";

    /// <summary>Queue users print to. Must match the name the installer created.</summary>
    public string QueueName { get; set; } = "Print Anywhere";

    /// <summary>Base address of the server app, e.g. https://print.example.org</summary>
    public string ServerUrl { get; set; } = "";

    /// <summary>
    /// Shared key presented as a bearer token. The agent has exactly one
    /// endpoint (upload) and no read access, so a leaked key permits submitting
    /// junk jobs - not reading anyone's documents.
    /// Written by the installer into a config file readable only by SYSTEM.
    /// </summary>
    public string ApiKey { get; set; } = "";

    public int PollSeconds { get; set; } = 5;

    /// <summary>
    /// Refuse to buffer a job larger than this in memory. Jobs above the limit
    /// are left in the queue and reported, rather than risking the service.
    /// </summary>
    public int MaxJobBytes { get; set; } = 200 * 1024 * 1024;

    /// <summary>
    /// Re-pause the queue if something resumed it. An unpaused capture queue
    /// silently discards work to the dead port, so this is not optional.
    /// </summary>
    public bool EnforcePaused { get; set; } = true;

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(QueueName))
            throw new InvalidOperationException("Agent:QueueName is required.");
        if (string.IsNullOrWhiteSpace(ServerUrl))
            throw new InvalidOperationException("Agent:ServerUrl is required.");
        if (!Uri.TryCreate(ServerUrl, UriKind.Absolute, out var uri))
            throw new InvalidOperationException($"Agent:ServerUrl is not a valid absolute URL: '{ServerUrl}'");
        if (uri.Scheme != Uri.UriSchemeHttps && !uri.IsLoopback)
            throw new InvalidOperationException(
                "Agent:ServerUrl must be https (documents are uploaded over it). http is permitted only for loopback during development.");
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Agent:ApiKey is required.");
        if (PollSeconds < 1) throw new InvalidOperationException("Agent:PollSeconds must be at least 1.");
    }
}
