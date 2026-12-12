namespace HagiCode.Libs.Providers.Grok;

/// <summary>
/// One image sent with a Grok prompt as an inline ACP image block.
/// </summary>
/// <remarks>
/// The bytes are sent only when the agent advertises <c>promptCapabilities.image</c>. Otherwise the execution fails, so an
/// image is never dropped silently.
/// </remarks>
/// <param name="MediaType">The image media type, for example <c>image/png</c>.</param>
/// <param name="Bytes">The image bytes.</param>
public sealed record GrokImageAttachment(string MediaType, byte[] Bytes)
{
    /// <summary>
    /// Returns the media type and byte count only. The bytes never appear in the text form.
    /// </summary>
    public override string ToString()
    {
        return $"{nameof(GrokImageAttachment)} {{ MediaType = {MediaType}, ByteCount = {Bytes?.Length ?? 0} }}";
    }
}
