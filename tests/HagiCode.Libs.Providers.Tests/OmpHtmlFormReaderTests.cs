using System.Text.Json;
using HagiCode.Libs.Core.Transport;
using HagiCode.Libs.Providers.Omp;
using Shouldly;

namespace HagiCode.Libs.Providers.Tests;

// The OMP 19 form dialog: the HTML that the built-in ask tool sends as one request, read into the questions the ask tool asked.
// Fixtures/Omp holds the form of each 19.2.1 ask capture; the other cases are hand-written markup for each supported control and
// for each shape the reader refuses.
public sealed class OmpHtmlFormReaderTests
{
    [TestCase("ask-one-question-19.2.1", "color", "Colour", false, "Red,Blue")]
    [TestCase("ask-cancelled-19.2.1", "color", "Colour", false, "Red,Blue")]
    [TestCase("ask-timed-out-19.2.1", "color", "Colour", false, "Red,Blue")]
    [TestCase("ask-rejected-answers-19.2.1", "color", "Colour", false, "Red,Blue")]
    [TestCase("steer-ask-open-19.2.1", "color", "Colour", false, "Red,Blue")]
    [TestCase("ask-multi-select-19.2.1", "tags", "Tags", true, "alpha,beta,gamma")]
    [TestCase("ask-free-text-19.2.1", "note", "Note", false, "")]
    public void Each_form_fixture_reads_to_the_question_the_ask_tool_asked(string fixture, string id, string text, bool multi, string labels)
    {
        var request = ReadFixture(fixture);

        request.IsForm.ShouldBeTrue();
        request.RequestId.ShouldBe("dialog-2");
        var question = request.Questions.ShouldHaveSingleItem();
        question.Id.ShouldBe(id);
        question.Question.ShouldBe(text);
        question.MultiSelect.ShouldBe(multi);
        question.Options.Select(static option => option.Label).ShouldBe(labels.Split(',', StringSplitOptions.RemoveEmptyEntries));
    }

    [Test]
    public void The_two_questions_of_a_form_are_read_in_the_order_of_the_form()
    {
        var request = ReadFixture("ask-two-questions-19.2.1");

        request.Questions.Select(static question => question.Id).ShouldBe(["color", "size"]);
        request.Questions.Select(static question => question.Question).ShouldBe(["Colour", "Size"]);
        request.Questions[1].Options.Select(static option => option.Label).ShouldBe(["Small", "Large"]);
    }

    [Test]
    public void A_form_request_is_converted_into_the_ask_frame_the_caller_reads()
    {
        var request = ReadFixture("ask-two-questions-19.2.1");

        var frame = request.ToAskFrame();

        frame.GetProperty("method").GetString().ShouldBe("ask");
        frame.GetProperty("id").GetString().ShouldBe("dialog-2");
        var questions = frame.GetProperty("questions").EnumerateArray().ToList();
        questions.Select(static question => question.GetProperty("question").GetString()).ShouldBe(["Colour", "Size"]);
        questions[0].GetProperty("multi").GetBoolean().ShouldBeFalse();
        questions[0].GetProperty("options")[0].GetProperty("label").GetString().ShouldBe("Red");
        OmpUserInputRequest.TryFromCliMessage(new CliMessage(OmpUserInputRequest.MessageType, frame), out var parsed).ShouldBeTrue();
        parsed.Questions.Select(static question => question.Id).ShouldBe(["color", "size"]);
    }

    [TestCase("""<form><fieldset><legend>Count</legend><input type="number" name="count"></fieldset></form>""", "the form control \"number\" named \"count\" is not supported")]
    [TestCase("""<form><fieldset><legend>Agree</legend><input type="checkbox" name="agree" value="yes"></fieldset></form>""", "the checkbox named \"agree\" is alone")]
    [TestCase("""<form><fieldset><legend>Size</legend><input type="radio" name="a" value="x"></fieldset><fieldset><legend>Size</legend><input type="radio" name="b" value="y"></fieldset></form>""", "two questions have the same text \"Size\"")]
    [TestCase("""<form><input type="radio" name="p" value="a"><input type="text" name="p"></form>""", "the control name \"p\" is used by two kinds of control")]
    [TestCase("""<form><p>Nothing to answer.</p></form>""", "the form has no named control")]
    public void A_form_the_reader_does_not_support_is_refused_with_the_reason(string html, string reason)
    {
        OmpHtmlFormReader.TryRead(html, out _, out var actual).ShouldBeFalse();
        actual.ShouldContain(reason);
    }

    [Test]
    public void A_hidden_submit_or_disabled_control_is_not_a_question_or_an_option()
    {
        const string html = """
            <form>
              <input type="hidden" name="csrf" value="token">
              <fieldset>
                <legend>Pick</legend>
                <label><input type="radio" name="p" value="a"> a</label>
                <label><input type="radio" name="p" value="b" disabled> b</label>
              </fieldset>
              <input type="submit" name="go" value="Send">
            </form>
            """;

        OmpHtmlFormReader.TryRead(html, out var questions, out var reason).ShouldBeTrue(reason);
        questions.ShouldHaveSingleItem().Options.ShouldBe([new OmpUserQuestionOption("a", string.Empty)]);
    }

    [Test]
    public void A_select_is_read_under_its_label_without_its_options_text_and_skips_the_placeholder_and_disabled_options()
    {
        const string html = """
            <form><label>Level <select name="level"><option value="">choose one</option><option value="low">Low</option><option value="high" disabled>High</option></select></label></form>
            """;

        OmpHtmlFormReader.TryRead(html, out var questions, out var reason).ShouldBeTrue(reason);
        var question = questions.ShouldHaveSingleItem();
        question.Id.ShouldBe("level");
        question.Question.ShouldBe("Level");
        question.MultiSelect.ShouldBeFalse();
        question.Options.ShouldBe([new OmpUserQuestionOption("low", "Low")]);
    }

    [Test]
    public void A_multiple_select_is_a_multi_select_question_and_a_textarea_is_free_text()
    {
        const string html = """
            <form>
              <label>Channels <select name="channels" multiple><option>email</option><option>sms</option></select></label>
              <label>Why <textarea name="why">ignored default</textarea></label>
            </form>
            """;

        OmpHtmlFormReader.TryRead(html, out var questions, out var reason).ShouldBeTrue(reason);
        questions.Count.ShouldBe(2);
        questions[0].Question.ShouldBe("Channels");
        questions[0].MultiSelect.ShouldBeTrue();
        questions[0].Options.Select(static option => option.Label).ShouldBe(["email", "sms"]);
        questions[1].Question.ShouldBe("Why");
        questions[1].MultiSelect.ShouldBeFalse();
        questions[1].Options.ShouldBeEmpty();
    }

    [Test]
    public void An_option_description_is_its_visible_text_when_that_text_differs_from_the_value()
    {
        const string html = """
            <form><fieldset><legend>Size</legend>
              <label><input type="radio" name="size" value="S"> Small (fits a pocket)</label>
              <label><input type="radio" name="size" value="M"> M</label>
            </fieldset></form>
            """;

        OmpHtmlFormReader.TryRead(html, out var questions, out var reason).ShouldBeTrue(reason);
        questions.ShouldHaveSingleItem().Options.ShouldBe(
        [
            new OmpUserQuestionOption("S", "Small (fits a pocket)"),
            new OmpUserQuestionOption("M", string.Empty)
        ]);
    }

    [Test]
    public void A_form_answer_frame_writes_one_value_per_control_name()
    {
        var colour = new OmpUserQuestion("color", "Colour", string.Empty, false,
            [new OmpUserQuestionOption("Red", string.Empty), new OmpUserQuestionOption("Blue", string.Empty)]);
        var tags = new OmpUserQuestion("tags", "Tags", string.Empty, true,
            [new OmpUserQuestionOption("alpha", string.Empty), new OmpUserQuestionOption("beta", string.Empty)]);
        var note = new OmpUserQuestion("note", "Note", string.Empty, false, []);

        OmpRpcProtocol.BuildFormAnswers("dialog-2", [colour, tags, note], [
                OmpAskAnswer.From(colour, "Blue"),
                OmpAskAnswer.From(tags, "alpha, beta"),
                OmpAskAnswer.From(note, "free text answer")
            ])
            .ShouldBe("""{"type":"extension_ui_response","id":"dialog-2","data":{"color":"Blue","tags":["alpha","beta"],"note":"free text answer"}}""");
    }

    [Test]
    public void A_single_choice_answer_that_is_not_an_offered_label_is_sent_as_the_text_typed()
    {
        var colour = new OmpUserQuestion("color", "Colour", string.Empty, false,
            [new OmpUserQuestionOption("Red", string.Empty), new OmpUserQuestionOption("Blue", string.Empty)]);

        OmpRpcProtocol.BuildFormAnswers("dialog-2", [colour], [OmpAskAnswer.From(colour, "Purple")])
            .ShouldBe("""{"type":"extension_ui_response","id":"dialog-2","data":{"color":"Purple"}}""");
    }

    [Test]
    public void A_request_with_an_unknown_method_or_no_html_is_not_read_as_a_question()
    {
        const string select = """{"type":"extension_ui_request","id":"s-1","method":"select","title":"Pick one","options":["a","b"]}""";
        const string noHtml = """{"type":"extension_ui_request","id":"f-1","method":"form"}""";

        OmpUserInputRequest.TryParseAny(Parse(select), out _, out var selectReason).ShouldBeFalse();
        selectReason.ShouldContain("is not a question");
        OmpUserInputRequest.TryParseAny(Parse(noHtml), out _, out var htmlReason).ShouldBeFalse();
        htmlReason.ShouldContain("no id or html");
    }

    private static OmpUserInputRequest ReadFixture(string fixture)
    {
        var line = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Omp", fixture + ".jsonl"))
            .Single(static line => line.Contains("\"method\":\"form\"", StringComparison.Ordinal));
        OmpUserInputRequest.TryParseAny(Parse(line), out var request, out var reason).ShouldBeTrue(reason);
        return request;
    }

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();
}
