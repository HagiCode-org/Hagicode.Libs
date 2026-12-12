using HagiCode.Libs.ConsoleTesting;
using HagiCode.Libs.Providers;
using HagiCode.Libs.Providers.Grok;

namespace HagiCode.Libs.Grok.Console.Scenarios;

public static class ImageScenario
{
    public static ProviderConsoleScenario<ICliProvider<GrokOptions>> Create(GrokConsoleExecutionOptions executionOptions)
    {
        ArgumentNullException.ThrowIfNull(executionOptions);

        return new ProviderConsoleScenario<ICliProvider<GrokOptions>>(
            "Image",
            "Send an image as an inline ACP image block and verify that the answer is about it.",
            (provider, cancellationToken) => ExecuteAsync(provider, executionOptions, cancellationToken));
    }

    private static async Task<ProviderConsoleScenarioResult> ExecuteAsync(
        ICliProvider<GrokOptions> provider,
        GrokConsoleExecutionOptions executionOptions,
        CancellationToken cancellationToken)
    {
        var path = Path.GetFullPath(executionOptions.ImagePath!);
        if (!File.Exists(path))
        {
            return Fail(provider, $"Image file was not found: {path}");
        }

        var mediaType = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            _ => null
        };
        if (mediaType is null)
        {
            return Fail(provider, "Only PNG and JPEG images are supported by the image scenario.");
        }

        var options = executionOptions.CreateBaseOptions() with
        {
            ImageAttachments = [new GrokImageAttachment(mediaType, await File.ReadAllBytesAsync(path, cancellationToken))]
        };

        var result = await GrokScenarioMessageReader.ReadExecutionResultAsync(
            provider,
            options,
            "Name the main colour of this image. Reply with only the colour name.",
            cancellationToken);

        if (result.Messages.Count == 0)
        {
            return Fail(provider, "No assistant messages received for the image prompt.");
        }

        if (executionOptions.ImageExpectation is { Length: > 0 } expected &&
            !result.AssistantText.Contains(expected, StringComparison.OrdinalIgnoreCase))
        {
            return Fail(provider, $"Expected the image answer to contain '{expected}' but got: {result.AssistantText}");
        }

        return new ProviderConsoleScenarioResult(provider.Name, "Image", true, 0);
    }

    private static ProviderConsoleScenarioResult Fail(ICliProvider<GrokOptions> provider, string message)
    {
        return new ProviderConsoleScenarioResult(provider.Name, "Image", false, 0, ErrorMessage: message);
    }
}
