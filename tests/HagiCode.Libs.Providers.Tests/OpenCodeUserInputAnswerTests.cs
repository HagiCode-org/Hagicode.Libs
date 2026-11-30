using HagiCode.Libs.Providers.OpenCode;
using Shouldly;

namespace HagiCode.Libs.Providers.Tests;

// The answer encoding of one OpenCode question form: labels go to the field, free text goes to the custom field.
public sealed class OpenCodeUserInputAnswerTests
{
    private const string Question = "Which colour?";

    [Test]
    public void A_chosen_single_label_is_sent_as_the_field_value()
    {
        var content = OpenCodeUserInput.CreateElicitationContent(
            SingleChoice(),
            Answer(["blue"]));

        content["q0"].ShouldBe("blue");
        content.ContainsKey("q0_custom").ShouldBeFalse();
    }

    [Test]
    public void Free_text_that_matches_no_label_is_sent_in_the_custom_field_and_not_as_a_choice()
    {
        var content = OpenCodeUserInput.CreateElicitationContent(
            SingleChoice(),
            Answer(["purple"]));

        content.ContainsKey("q0").ShouldBeFalse();
        content["q0_custom"].ShouldBe("purple");
    }

    [Test]
    public void Multi_select_sends_the_chosen_labels_as_a_list_and_the_free_text_in_the_custom_field()
    {
        var content = OpenCodeUserInput.CreateElicitationContent(
            MultiChoice(),
            Answer(["blue", "purple", "  "]));

        content["q0"].ShouldBeOfType<List<string>>().ShouldBe(new[] { "blue" });
        content["q0_custom"].ShouldBe("purple");
    }

    [Test]
    public void A_question_with_no_answer_is_left_out_of_the_reply()
    {
        var content = OpenCodeUserInput.CreateElicitationContent(
            SingleChoice(),
            new OpenCodeUserInputResponse(new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)));

        content.ShouldBeEmpty();
    }

    private static OpenCodeUserInputRequest SingleChoice() => Request(multiSelect: false);

    private static OpenCodeUserInputRequest MultiChoice() => Request(multiSelect: true);

    private static OpenCodeUserInputRequest Request(bool multiSelect)
    {
        return new OpenCodeUserInputRequest(
            "elicit-1",
            "session-1",
            "question-1",
            [
                new OpenCodeUserQuestion(
                    Question,
                    "Colour",
                    multiSelect,
                    [
                        new OpenCodeUserQuestionOption("blue", "Calm"),
                        new OpenCodeUserQuestionOption("red", "Warm"),
                    ]),
            ]);
    }

    private static OpenCodeUserInputResponse Answer(IReadOnlyList<string> values)
    {
        return new OpenCodeUserInputResponse(new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
        {
            [Question] = values,
        });
    }
}
