using System.IO;
using System.Reflection;

namespace czytAI_i_sluchAI_ai.Agents.Prompts;

/// <summary>
/// Reads prompts stored as Markdown files in this folder.
/// </summary>
/// <remarks>
/// The files are embedded in the executable (see the .csproj), so they always ship with
/// the app and cannot go missing from the output folder. Editing a prompt therefore
/// requires a rebuild.
/// </remarks>
public static class AgentPrompts
{
    public static string LoadSystemPrompt() => LoadEmbedded("SystemPrompt.md");

    private static string LoadEmbedded(string fileName)
    {
        // The resource name is set to the bare file name by LogicalName in the .csproj.
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(fileName)
            ?? throw new InvalidOperationException($"Embedded prompt '{fileName}' was not found.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
