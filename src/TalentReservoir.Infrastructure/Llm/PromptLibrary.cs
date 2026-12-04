using System.Reflection;

namespace TalentReservoir.Infrastructure.Llm;

/// <summary>Versioned prompts from /prompts, embedded in the assembly (doc 04 §7). The version is stored with every result.</summary>
public static class PromptLibrary
{
    public const string ExtractionVersion = "extraction.v1";
    public const string ExtractionSchema = "cv_extraction.v1";
    public const string CvTextPlaceholder = "{{CV_TEXT}}";

    public static string Get(string version)
    {
        var name = $"TalentReservoir.Infrastructure.Prompts.{version}.md";
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)
                           ?? throw new InvalidOperationException($"Prompt {version} is not embedded.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
