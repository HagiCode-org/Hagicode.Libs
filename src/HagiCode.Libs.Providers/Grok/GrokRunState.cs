namespace HagiCode.Libs.Providers.Grok;

/// <summary>
/// Mutable facts about one Grok execution that the permission handler and the terminal mapping share.
/// </summary>
internal sealed class GrokRunState
{
    /// <summary>Gets or sets a value indicating that a permission request was answered with a reject option.</summary>
    public volatile bool PermissionRejected;

    /// <summary>Gets or sets a value indicating that at least one assistant text chunk was streamed for this run.</summary>
    public volatile bool AssistantTextStreamed;
}
