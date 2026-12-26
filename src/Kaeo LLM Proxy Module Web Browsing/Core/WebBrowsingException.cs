namespace Kaeo.LlmProxy.Module.WebBrowsing.Core;

/// <summary>
/// A refusal or a browser failure turned into a message that is safe to hand back to an MCP client.
/// Thrown instead of letting Playwright's own exceptions reach the tool surface, which would leak
/// driver paths and stack traces into a model's context.
/// </summary>
public sealed class WebBrowsingException : Exception
{
    public WebBrowsingException(string message)
        : base(message)
    {
    }

    public WebBrowsingException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
