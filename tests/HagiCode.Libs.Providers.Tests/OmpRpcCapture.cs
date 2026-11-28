namespace HagiCode.Libs.Providers.Tests;

// Real omp 18.10.4 --mode rpc-ui captures for openspec change omp-steer-support (tasks 1.1 to 1.8). Captured 2026-10-26 through a
// stdin/stdout harness: `omp --mode rpc-ui --no-session --model omniroute/claude/claude-haiku-5-5`, a clean environment (HOME and
// PATH only) and a scratch working directory outside the home directory. One haiku call per run; set_ask_dialog was enabled the
// way the provider enables it. Fixtures: Fixtures/Omp/steer-*.jsonl, the stdout frames of each run in order. Sanitized: session id,
// tool call ids and dialog ids replaced by stable names, probe request ids replaced by the ids OmpRpcProtocol writes
// (hagicode-prompt, hagicode-get-state, hagicode-set-ask-dialog, hagicode-set-interrupt-mode, hagicode-steer-<n>), the model
// renamed to mock-model and the provider to mock, host paths replaced. Otherwise the frames are as omp wrote them, including the
// message_update deltas and the available_commands_update and setWidget noise that the parser must ignore.
//
// GATE: verified, with two conditions the provider must keep. Tasks 3 and 5 apply; the disproved outcome (task 8) does not.
//  (a) Interrupt mode "wait" must be set (set_interrupt_mode) whenever a steering handle is attached. The default "immediate"
//      backgrounds a running bash tool when a steer arrives (P3).
//  (b) The accepting window closes at the yielding agent_end (prompt_result with agentInvoked true). A steer after it is refused and
//      never written. omp would still take such a steer (P4), so the refusal is the provider's job, not omp's.
//
// P1 Reply. A steer is answered with { id: "hagicode-steer-<n>", type: "response", command: "steer", success: true } and no data
//    field. A bad steer is answered success false with an error text (P6). The reply comes in about 1 ms mid-run and 11 to 18 ms
//    when sent right after a settle (steer-after-settled, steer-after-agent-end-background). A queue_update { steering: [...] }
//    lists the text just before the reply.
// P2 Consumption. A user message_start (and message_end) whose message has "steering": true and one text block equal to the steer
//    text is the signal. It starts the next turn (turn_start), after turn_end of the turn that was running, never inside it. A
//    queue_update that drops the text comes right before it, but the drop alone is not used. The run's own prompt echo has no
//    steering flag. Steers are delivered one per turn (steeringMode one-at-a-time).
// P3 Tool calls. get_state reports interruptMode "immediate" by default. A steer then backgrounds the running bash tool:
//    tool_execution_end carries "Backgrounded early to handle an incoming message; the command keeps running", the steered turn
//    starts while the command still runs, and the real output arrives later as a custom async-result message (steer-tool-call).
//    After set_interrupt_mode "wait" (answered success) the tool finishes with its real result (TOOLDONE, 8.37 s wall time) and
//    the steered turn starts only after tool_execution_end (steer-tool-call-wait). The steer reply is immediate in both modes.
// P4 Settling. prompt_result { sessionSettled: true } is followed at once by session_settled. A steer sent after session_settled
//    is answered success true and starts a new run at once (agent_start, then the steering user message; steer-after-settled).
//    With background work pending (prompt_result { sessionSettled: false }), a steer sent after the yield is also accepted and
//    consumed in a new run at once, not after the background job; the background result then wakes a turn and session_settled
//    follows (steer-after-agent-end-background). Closing stdin during a run (steer-eof): the steer was answered success true, the
//    turn was cut off, no steering message and no session_settled followed, and omp exited 0. An accepted steer still open at exit
//    is never consumed.
// P5 Open ask. With an ask dialog open (extension_ui_request, method "ask") the steer is answered success true. The dialog stays
//    open: no cancel frame, no change. The steer is consumed only after the answer's tool result ("User selected: Blue"), as a
//    steering user message, and the ask tool is not backgrounded by it (steer-ask-open).
// P6 Edge texts (steer-edge-cases, one run, steers sent while streaming):
//    - "" is answered success true but dropped: it never appears in a queue_update and is never injected. The provider refuses
//      blank text before any write.
//    - a missing message is answered success false, error "undefined is not an object (evaluating 'R.trim')"; a numeric message
//      42 is answered success false, error "R.trim is not a function. (In 'R.trim()', 'R.trim' is undefined)". Both are NotSteerable.
//    - two steers with the same id ("dup") are both answered success true and both injected, so omp does not reject a duplicate
//      id; the provider refuses the second one itself.
//    - two steers with identical text ("SAME-TEXT") are both queued and injected in order, one turn each (FIFO).
//    - a steer equal to the prompt text is queued and injected as a steering message; the flag tells it apart from the prompt echo.
//    - "/help" is injected unchanged: no rewrite, no command run.
//    Not observed: an injection that arrives before its reply. In every capture the reply came first, so the tracker's
//    injection-before-reply state is kept for safety, not for a recorded case.
// omp 19.2.1 (openspec verify-repair-omp-provider-19-2-1, captured 2026-11-28). `omp --version` printed 19.2.1 from an isolated
// prefix (~/.claude-tmp scratch, not the local omp). Driven by a throwaway stdin/stdout harness outside the repositories, `omp --mode
// rpc-ui --no-session` with a scratch HOME and a scratch working directory outside the home directory
// (/run/user/1000/omp-verify-19.2.1-work). Model: a Claude Haiku 5.5 model through the magpie gateway at 127.0.0.1:3425; the omniroute
// gateway at 127.0.0.1:20128 was not running, so the 18.10.4 provider name omniroute is not what 19.2.1 used. A first capture set run
// with a cwd under the home directory leaked the user's skill names and was discarded, not kept. Sanitized as the 18.10.4 captures
// were (session, tool and dialog ids, host paths, model renamed mock-model, provider renamed mock). Fixtures: the 18 files
// Fixtures/Omp/<name>-19.2.1.jsonl, 18 files: set-ask-dialog-accepted, ask-one-question, ask-two-questions, ask-multi-select,
// ask-free-text, ask-cancelled, ask-rejected-answers, ask-timed-out, resume-rpc-ui, image-prompt, and the 8 steer captures in
// Steer19FixtureNames.
//
// DEVIATION (harness): the ask, steer and image captures carry no get_state reply, and the set_ask_dialog reply only where the
// scenario enabled it. The harness wrote the prompt only, so its frames are replayed through ReadReplayFixture, which supplies the
// replies the provider waits for: set_ask_dialog accepted (after ready), and get_state with the sanitized session id
// 01a00000-0000-7000-8000-000000000001. The replies that are not in a capture are synthesized, not observed.
//
// PER PATH
// ask: CHANGED, repaired. omp 19.2.1 sends one method "form" request (the built-in ask tool; html with one form) where 18.10.4 sent
//    method "ask" with a questions array. Each question is one control named by its question id: radio (single choice), a checkbox
//    group (multi), select, text input and textarea. The answer goes back as extension_ui_response { id, data: { name: value } }, with an
//    array for a multi-select control. The reader is OmpUserInput.TryParseAny (method dispatch) and OmpHtmlFormReader; a form the reader
//    cannot read is declined with cancelled true and the run fails with the reason (no silent wait). Form questions carry no header.
//    Captured outcomes, each pinned in OmpProviderUserQuestionTests / OmpHtmlFormReaderTests:
//      answered (one question, two questions, multi-select, free text): ask-one-question, ask-two-questions, ask-multi-select,
//        ask-free-text (pinned: The_form_answers_are_written..., A_multi_select_form_answer..., A_form_dialog_reaches_the_handler...).
//      host cancelled: ask-cancelled. The host's cancelled true makes the ask tool end "Ask tool was cancelled by the user" and the
//        prompt_result status aborted (pinned: A_form_the_host_cancels_is_written_as_cancelled...).
//      omp timed out: ask-timed-out (the form's timeout is 3000 ms). omp sends a cancel frame for dialog-2 and submits the current values
//        (none); the host writes nothing (pinned: A_form_omp_times_out_is_closed_by_omps_cancel_frame...).
//      an unoffered value: ask-rejected-answers. omp did NOT refuse {"color":"NOT-AN-OFFERED-VALUE"} for a radio group; it echoed the
//        value back as the answer. The provider writes the typed text as the control's value (pinned: An_unoffered_single_choice_value...).
//        OPEN DESIGN QUESTION: should free text on a single-choice form control be refused by the provider instead? Not changed here.
//      opt-in: set_ask_dialog was accepted by 19.2.1 in every ask capture. The 18.10.4 rejection could not be reproduced on 19.2.1, so
//        the refusal path is pinned on the 19.2.1 startup with the 18.10.4 reply (A_refused_set_ask_dialog_on_the_19_startup...). That
//        pins the provider's fallback, not omp 19.2.1's behaviour.
// resume: UNCHANGED. resume-rpc-ui-19.2.1: the reported session id is the requested one ("resumed"); the reply is "TWO"; a --resume id
//    that does not exist fails at startup with stderr `Error: Session "<id>" not found.` and the run ends with that text (pinned:
//    A_resumed_session_on_omp_19_2_1..., and the 19.2.1 TestCase of A_startup_failure_before_the_handshake...).
// steer: CHANGED on one pin (P5), otherwise UNCHANGED. The steer reply, the consumption signal, the wait mode (interruptMode set before
//    the prompt; the tool keeps its real result, "Wall time: 6.04 seconds") and the settle window are as in the 18.10.4 notes.
//    P5 (open ask): on 19.2.1 a steer closes the open form itself (cancel frame for dialog-3 in steer-ask-open), the ask ends with
//    "Ask interrupted by message", the steer is consumed after that as a steering message, and the host writes no extension_ui_response.
//    18.10.4 kept the dialog open and answerable; that pin is not 19.2.1's. (Pinned: On_19_2_1_a_steer_during_an_open_form...)
//    P4: a steer after session_settled is answered success true by omp; the provider refuses it because its window is closed (pinned:
//    On_19_2_1_a_steer_after_the_execution_settled...). Each capture's steer text differs; the tests steer with the capture's text.
//    NOT CAPTURED on 19.2.1: the background-wake case (steer-after-agent-end-background, 18.10.4). The 19.2.1 harness has no such
//    scenario, so the provider's refusal of a steer after the yielding agent_end is pinned on 18.10.4 only.
//    P6 (edge texts): steer 1 is answered success true; steers 2 and 3, sent after the run settled, are answered success false. The
//    error texts name minified identifiers that differ from 18.10.4 (je.trim where 18.10.4 had R.trim). Pinned:
//    The_19_2_1_edge_case_replies_accept_the_first_steer... (success flags only).
// image: UNCHANGED shape. A prompt with one image is echoed as a user message with a text block and an image block (the captured image
//    is WebP; the sent prompt is not in the capture, so the frame is checked against the echoed block's keys and the test's own PNG).
//    Pinned: An_image_prompt_on_omp_19_2_1_sends_the_image_on_prompt...
//
// NOT EXERCISED (unverified on 19.2.1; not claimed by this record): RPC model controls, MCP SDK exports, xd:// devices, Gemini OAuth
// removal, browser-relay removal, v19.0.0 daemon merge, `omp ps --json`.
//
// REAL-CLI OPT-IN: OmpProviderRealCliUserQuestionTests was adjusted so its header and option-description assertions apply to the ask
// shape only (a form has no header). It was NOT run against omp 19.2.1 with its switch on; the default run skips it (External category,
// and ExternalGate ignores the test without its switch).
//
// REGISTRY: the design's last-verified-version registry was not found in this repository, so no version is asserted here.
//
// GATE: 19.2.1 NOT verified yet. Open paths: ask (the opt-in refusal was never captured on 19.2.1, because omp accepted set_ask_dialog
// in every run, so its pin is synthesized) and steer (the background-wake case above was not captured). Ask outcomes (answered,
// cancelled, timed out, unoffered value), resume, image and the captured steer cases pass their replay tests. The real-CLI opt-in
// test was not run, and the free-text-on-single-choice question is open.
internal static class OmpRpcCapture
{
    /// <summary>The steer captures in Fixtures/Omp. Each file is the stdout of one run, in order.</summary>
    public static IReadOnlyList<string> SteerFixtureNames { get; } =
    [
        "steer-baseline-no-steer",
        "steer-text-stream",
        "steer-tool-call",
        "steer-tool-call-wait",
        "steer-after-agent-end-background",
        "steer-after-settled",
        "steer-eof",
        "steer-ask-open",
        "steer-edge-cases"
    ];

    /// <summary>The omp 19.2.1 steer captures in Fixtures/Omp, named with their -19.2.1 suffix. Replay them with <see cref="ReadReplayFixture" />.</summary>
    public static IReadOnlyList<string> Steer19FixtureNames { get; } =
    [
        "steer-baseline-no-steer-19.2.1",
        "steer-text-stream-19.2.1",
        "steer-tool-call-19.2.1",
        "steer-tool-call-wait-19.2.1",
        "steer-after-settled-19.2.1",
        "steer-ask-open-19.2.1",
        "steer-edge-cases-19.2.1",
        "steer-eof-19.2.1"
    ];

    private const string SetAskDialogReply =
        """{"id":"hagicode-set-ask-dialog","type":"response","command":"set_ask_dialog","success":true,"data":{"enabled":true}}""";

    /// <summary>The get_state reply of a capture that has none, with the sanitized session id (see the 19.2.1 notes below).</summary>
    private const string GetStateReply =
        """{"id":"hagicode-get-state","type":"response","command":"get_state","success":true,"data":{"sessionId":"01a00000-0000-7000-8000-000000000001"}}""";

    /// <summary>Reads one capture as its non-empty stdout lines.</summary>
    public static IReadOnlyList<string> ReadFixture(string name)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Omp", name + ".jsonl");
        return File.ReadAllLines(path).Where(static line => line.Length > 0).ToArray();
    }

    /// <summary>
    /// Reads a capture for replay through the provider. The 19.2.1 captures were recorded by a harness that wrote the prompt, and
    /// set_ask_dialog only where its scenario enabled it, so they have no get_state reply and some have no set_ask_dialog reply. The
    /// provider waits for both before it sends the prompt, so the replay supplies the replies it expects: set_ask_dialog right after
    /// ready (when <paramref name="withAskDialog" /> is set and the capture has none), then get_state (when the capture has none).
    /// Every other frame is kept in order.
    /// </summary>
    public static IReadOnlyList<string> ReadReplayFixture(string name, bool withAskDialog = true)
    {
        var lines = ReadFixture(name).ToList();
        if (withAskDialog && !lines.Any(static line => line.Contains("\"command\":\"set_ask_dialog\"", StringComparison.Ordinal)))
        {
            lines.Insert(IndexOf(lines, "\"type\":\"ready\"") + 1, SetAskDialogReply);
        }

        if (!lines.Any(static line => line.Contains("\"command\":\"get_state\"", StringComparison.Ordinal)))
        {
            var anchor = IndexOf(lines, "\"command\":\"set_ask_dialog\"");
            lines.Insert((anchor < 0 ? IndexOf(lines, "\"type\":\"ready\"") : anchor) + 1, GetStateReply);
        }

        return lines;
    }

    private static int IndexOf(IReadOnlyList<string> lines, string text) =>
        lines.ToList().FindIndex(line => line.Contains(text, StringComparison.Ordinal));
}

// END-TO-END CHECK (openspec omp-steer-support, task 7.1; 2026-10-26). Real omp 18.10.4 through OmpProvider and the default
// CliProcessManager with EnvironmentCliResourceLimitProvider (AGENT_MEM_MAX=4G). Command: omp --mode rpc-ui --model
// omniroute/claude/claude-haiku-5-5 --no-session, in a scratch directory outside the home directory. Environment: HOME, PATH,
// AGENT_MEM_MAX, XDG_RUNTIME_DIR and DBUS_SESSION_BUS_ADDRESS. The last two are needed by the systemd user manager: without them
// the trial scope fails and no limit is applied. The harness was a throwaway program outside the repositories. Results, one run
// per scenario, observed through OmpProvider's CliMessage stream and OmpRunSteering.OutcomeObserved:
//  streaming: the steer was issued at the first assistant message. steerResult Sent, outcomes [steer-1=Consumed] (one). The
//    final text ends with PINEAPPLE, so the steered instruction took effect after the turn that was running.
//  tool call: the steer was issued at tool.call, while `sleep 6 && echo TOOLDONE` ran. steerResult Sent, outcomes [steer-1=Consumed]
//    (one). tool.completed came about 6 s after the call and the reply contains TOOLDONE, so the tool was not backgrounded. The final
//    text is "TOOLDONE | PINEAPPLE".
//  memory cap: the omp process ran in its own transient scope run-p<pid>.scope with memory.max 4294967296 (4 GiB), read from
//    /proc/<pid>/cgroup during the run.
// Captured CliMessage sequences (the raw frames were not kept by the harness):
//   streaming: session.started, assistant (steer issued here), 30+ assistant, terminal.completed
//   tool call: session.started, tool.call, [steer issued], tool.completed, assistant x3, terminal.completed
// Gate unchanged: the wire facts above are the ones recorded in this file's findings and in Fixtures/Omp.
