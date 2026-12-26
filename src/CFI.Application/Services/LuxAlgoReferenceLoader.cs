using System.Reflection;

namespace CFI.Application.Services;

/// <summary>
/// Loads the LuxAlgo reference document from embedded resources.
/// Reads once at startup; the markdown is the foundation of system prompt
/// for AI trade evaluation (with prompt caching it's effectively free
/// after the first call).
/// </summary>
public static class LuxAlgoReferenceLoader
{
    private static readonly Lazy<string> _content = new(LoadFromAssembly);

    public static string GetReferenceDocument() => _content.Value;

    private static string LoadFromAssembly()
    {
        var assembly = Assembly.GetExecutingAssembly();
        var resourceName = "CFI.Application.Resources.luxalgo_reference.md";

        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? assembly.GetManifestResourceStream(
                assembly.GetManifestResourceNames()
                    .FirstOrDefault(n => n.EndsWith("luxalgo-reference.md")
                                       || n.EndsWith("luxalgo_reference.md"))
                ?? throw new InvalidOperationException(
                    "luxalgo-reference.md not found in embedded resources. " +
                    "Check CFI.Application.csproj contains <EmbeddedResource Include=\"Resources\\luxalgo-reference.md\" />"));

        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
