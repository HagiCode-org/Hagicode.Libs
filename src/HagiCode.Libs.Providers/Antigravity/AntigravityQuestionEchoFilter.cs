using System.Text;
using HagiCode.Libs.Core.Transport;

namespace HagiCode.Libs.Providers.Antigravity;

/// <summary>
/// Drops the text copy of a question that agy writes right after its <c>ask_question</c> tool call.
/// </summary>
/// <remarks>
/// agy 1.5.17 answers the tool call with an <c>agent_message_chunk</c> that repeats the question and its options as a numbered
/// list (<c>What is your favourite colour?\n- [1] Blue\n- [2] Green</c>). The caller already shows the question as a form, so the
/// copy would appear as a second, plain-text question under it. Chunks are held back while they can still be the start of that
/// copy and are released unchanged as soon as they differ from it, so ordinary agent text is never lost.
/// </remarks>
internal sealed class AntigravityQuestionEchoFilter
{
    private readonly List<CliMessage> held = [];
    private readonly StringBuilder heldText = new();
    private string expected = string.Empty;

    /// <summary>Starts watching for the text copy of <paramref name="request"/>.</summary>
    public void Expect(AntigravityUserInputRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        // Text held for an earlier question cannot be told apart from the new one, so it is released by the caller first.
        var builder = new StringBuilder(expected);
        foreach (var question in request.Questions)
        {
            builder.Append(Normalize(question.Question));
            for (var index = 0; index < question.Options.Count; index++)
            {
                builder.Append("-[").Append(index + 1).Append(']').Append(Normalize(question.Options[index].Label));
            }
        }

        expected = builder.ToString();
    }

    /// <summary>Whether a question copy is being watched for.</summary>
    public bool IsActive => expected.Length > 0;

    /// <summary>
    /// Feeds one assistant text chunk.
    /// </summary>
    /// <returns>The messages to pass on now: none while the chunk is part of the copy, all held chunks plus this one otherwise.</returns>
    public IReadOnlyList<CliMessage> Offer(CliMessage message, string chunkText)
    {
        if (!IsActive)
        {
            return [message];
        }

        var candidate = heldText + Normalize(chunkText);
        if (candidate.Length == 0)
        {
            // Whitespace alone says nothing about the copy, so it stays with the held text.
            held.Add(message);
            return [];
        }

        if (expected.StartsWith(candidate, StringComparison.Ordinal))
        {
            held.Add(message);
            heldText.Clear().Append(candidate);
            if (candidate.Length == expected.Length)
            {
                Reset();
            }

            return [];
        }

        var released = held.Append(message).ToList();
        Reset();
        return released;
    }

    /// <summary>Releases what is held, because the turn ended before the copy was complete.</summary>
    public IReadOnlyList<CliMessage> Flush()
    {
        var released = held.ToList();
        Reset();
        return released;
    }

    private void Reset()
    {
        held.Clear();
        heldText.Clear();
        expected = string.Empty;
    }

    private static string Normalize(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var character in text)
        {
            if (!char.IsWhiteSpace(character))
            {
                builder.Append(character);
            }
        }

        return builder.ToString();
    }
}
