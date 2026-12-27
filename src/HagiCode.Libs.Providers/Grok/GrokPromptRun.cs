using System.Text.Json;
using HagiCode.Libs.Core.Acp;
using HagiCode.Libs.Core.Transport;

namespace HagiCode.Libs.Providers.Grok;

/// <summary>
/// Tracks the prompts of one Grok execution: the first prompt, and every steered prompt sent while one is running.
/// </summary>
/// <remarks>
/// <para>
/// The notification stream ends on the end-of-prompt marker, not on the prompt result. The prompt result can resolve before the
/// last updates have been pumped to the session channel, so stopping on the result drops them. Each answered prompt sent with
/// <see cref="IAcpSessionClient.SendPromptWithCompletionMarkerAsync"/> queues a <c>prompt_completed</c> marker after its updates,
/// in wire order. The stream stops when no prompt is outstanding and every prompt that was answered has delivered its marker.
/// </para>
/// <para>
/// A prompt that failed, or whose result was not an object, gets no marker. It is not counted as expected, so the stream still stops.
/// </para>
/// <para>
/// A steer cancels the running turn with <c>session/cancel</c> and then sends its own prompt, because Grok 2.x queues a prompt
/// sent while a turn runs instead of interrupting it.
/// </para>
/// <para>
/// The terminal message uses the result of the last prompt started, so a <c>cancelled</c> first prompt that a steer interrupted is
/// not reported as a cancel. A steer's outcome is decided, and the steer leaves the pending set, under the same lock that releases
/// the prompt. Once the stream has stopped, <see cref="Close"/> reports only steers that really are still pending.
/// </para>
/// </remarks>
internal sealed class GrokPromptRun
{
    private const string SessionUpdateMethod = "session/update";
    private const string CompletionMarkerKind = "prompt_completed";

    private readonly object _gate = new();
    private readonly IAcpSessionClient _sessionClient;
    private readonly string _sessionId;
    private readonly CancellationTokenSource _receiveCancellation;
    private readonly GrokRunSteering? _steering;
    private readonly HashSet<string> _pendingSteerIds = new(StringComparer.Ordinal);
    private Task<JsonElement>? _latestPrompt;
    private int _outstanding;
    private int _started;
    private int _unmarkedPrompts;
    private int _markersSeen;
    private bool _closed;
    private readonly bool _acceptsInlineImages;

    /// <summary>Initializes a new instance of the <see cref="GrokPromptRun" /> class.</summary>
    /// <param name="sessionClient">The ACP session client.</param>
    /// <param name="sessionId">The session the prompts run on.</param>
    /// <param name="receiveCancellation">The source that stops the notification stream once every prompt is finished and marked.</param>
    /// <param name="steering">The optional steering channel of the caller.</param>
    /// <param name="acceptsInlineImages">Whether the agent advertised image prompts on this connection.</param>
    public GrokPromptRun(
        IAcpSessionClient sessionClient,
        string sessionId,
        CancellationTokenSource receiveCancellation,
        GrokRunSteering? steering,
        bool acceptsInlineImages = false)
    {
        _sessionClient = sessionClient;
        _sessionId = sessionId;
        _receiveCancellation = receiveCancellation;
        _steering = steering;
        _acceptsInlineImages = acceptsInlineImages;
    }

    /// <summary>Gets the result of the most recently started prompt. It is <see langword="null" /> before the first prompt starts.</summary>
    public Task<JsonElement>? LatestPrompt
    {
        get
        {
            lock (_gate)
            {
                return _latestPrompt;
            }
        }
    }

    /// <summary>Starts the first prompt of the execution.</summary>
    public Task<JsonElement> StartFirstPrompt(string prompt, IReadOnlyList<AcpImageBlock> images, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _outstanding++;
            _started++;
        }

        return SendAndTrack(prompt, images, cancellationToken, steerId: null);
    }

    /// <summary>
    /// Attaches the steering channel. The channel accepts a steer only while a prompt is outstanding and the run is open.
    /// </summary>
    public void AttachSteering()
    {
        _steering?.Attach(TrySteer);
    }

    /// <summary>
    /// Records one end-of-prompt marker from the notification stream.
    /// </summary>
    /// <returns><see langword="true" /> when the stream can stop: no prompt is outstanding and every expected marker has arrived.</returns>
    public bool OnCompletionMarker()
    {
        lock (_gate)
        {
            _markersSeen++;
            return IsDrainedLocked();
        }
    }

    /// <summary>Returns whether a notification is an end-of-prompt marker.</summary>
    public static bool IsCompletionMarker(AcpNotification notification)
    {
        if (!string.Equals(notification.Method, SessionUpdateMethod, StringComparison.Ordinal))
        {
            return false;
        }

        var parameters = notification.Parameters;
        return parameters.ValueKind == JsonValueKind.Object &&
               parameters.TryGetProperty("update", out var update) &&
               update.ValueKind == JsonValueKind.Object &&
               update.TryGetProperty("sessionUpdate", out var kind) &&
               kind.ValueKind == JsonValueKind.String &&
               string.Equals(kind.GetString(), CompletionMarkerKind, StringComparison.Ordinal);
    }

    /// <summary>
    /// Stops accepting steers, detaches the steering channel, and reports every steer still pending as not consumed.
    /// </summary>
    public void Close()
    {
        List<string> abandoned;
        lock (_gate)
        {
            if (_closed)
            {
                return;
            }

            _closed = true;
            abandoned = _pendingSteerIds.ToList();
            _pendingSteerIds.Clear();
        }

        _steering?.Detach();
        foreach (var steerId in abandoned)
        {
            _steering?.RaiseOutcome(steerId, GrokSteerOutcome.NotConsumed);
        }
    }

    private async Task<GrokSteerResult> TrySteer(
        string steerId,
        string text,
        IReadOnlyList<GrokImageAttachment> images,
        CancellationToken cancellationToken)
    {
        // Refused before the running turn is touched: the first prompt fails rather than drop an image, so a steer with an
        // image the agent cannot take is not sent at all.
        if (images.Count > 0 && !_acceptsInlineImages)
        {
            return GrokSteerResult.NotSteerable;
        }

        var blocks = images.Select(static image => new AcpImageBlock(image.MediaType, Convert.ToBase64String(image.Bytes))).ToArray();

        lock (_gate)
        {
            // Checked and counted under one lock, so the stream cannot stop between the check and the send.
            if (_closed || _outstanding == 0)
            {
                return GrokSteerResult.NotSteerable;
            }

            _outstanding++;
            _started++;
            _pendingSteerIds.Add(steerId);
        }

        // Grok 2.x queues a second session/prompt behind the running turn, so the steer would wait for the turn to finish. Cancel the
        // running turn first, in wire order before the steered prompt, so the steer takes effect at once. A failed cancel is not fatal:
        // the steered prompt is still sent and simply runs after the turn, as it did before.
        await TryCancelRunningTurnAsync(cancellationToken).ConfigureAwait(false);

        _ = SendAndTrack(text, blocks, cancellationToken, steerId);
        return GrokSteerResult.Sent;
    }

    private async Task TryCancelRunningTurnAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _sessionClient.CancelSessionAsync(_sessionId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Interrupting is best effort.
        }
    }

    private Task<JsonElement> SendAndTrack(string text, IReadOnlyList<AcpImageBlock> images, CancellationToken cancellationToken, string? steerId)
    {
        Task<JsonElement> prompt;
        try
        {
            prompt = _sessionClient.SendPromptWithCompletionMarkerAsync(_sessionId, text, images, cancellationToken);
        }
        catch (Exception ex)
        {
            prompt = Task.FromException<JsonElement>(ex);
        }

        lock (_gate)
        {
            _latestPrompt = prompt;
        }

        _ = FinishAsync(prompt, steerId);
        return prompt;
    }

    private async Task FinishAsync(Task<JsonElement> prompt, string? steerId)
    {
        string? stopReason = null;
        var failed = false;
        var hasObjectResult = false;
        try
        {
            var result = await prompt.ConfigureAwait(false);
            stopReason = TryGetStopReason(result);
            hasObjectResult = result.ValueKind == JsonValueKind.Object;
        }
        catch (Exception)
        {
            // The failure is reported by the caller that reads the latest prompt.
            failed = true;
        }

        var stopReceive = false;
        var steerPending = false;
        lock (_gate)
        {
            // The steer leaves the pending set in the same step that releases its prompt, so Close never sees a finished steer.
            if (steerId is not null)
            {
                steerPending = _pendingSteerIds.Remove(steerId);
            }

            // A prompt without an object result gets no marker, so it must not be waited for.
            if (failed || !hasObjectResult)
            {
                _unmarkedPrompts++;
            }

            _outstanding--;
            stopReceive = IsDrainedLocked();
        }

        if (steerId is not null && steerPending)
        {
            var consumed = !failed && !string.Equals(stopReason, "cancelled", StringComparison.OrdinalIgnoreCase);
            _steering?.RaiseOutcome(steerId, consumed ? GrokSteerOutcome.Consumed : GrokSteerOutcome.NotConsumed);
        }

        if (stopReceive)
        {
            TryCancelReceive();
        }
    }

    /// <summary>Requires the lock. True when no prompt is outstanding and every marked prompt has delivered its marker.</summary>
    private bool IsDrainedLocked()
    {
        return _outstanding == 0 && _markersSeen >= _started - _unmarkedPrompts;
    }

    private void TryCancelReceive()
    {
        try
        {
            _receiveCancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static string? TryGetStopReason(JsonElement result)
    {
        return result.ValueKind == JsonValueKind.Object &&
               result.TryGetProperty("stopReason", out var stopReason) &&
               stopReason.ValueKind == JsonValueKind.String
            ? stopReason.GetString()
            : null;
    }
}
